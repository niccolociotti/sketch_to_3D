"""Sketch-to-image SDXL/ControlNet inference inside the Flask process."""

import io
import json
import os
import random
import uuid
from pathlib import Path

import numpy as np
import torch
from PIL import Image, ImageChops

from services.comfyui_bootstrap import (
    add_comfyui_to_path,
    comfyui_not_found_message,
    patch_torch_for_comfyui,
)

add_comfyui_to_path()
patch_torch_for_comfyui(torch)

try:
    import folder_paths
    from nodes import NODE_CLASS_MAPPINGS
    COMFYUI_IMPORT_ERROR = None
except Exception as exc:
    COMFYUI_IMPORT_ERROR = exc
    NODE_CLASS_MAPPINGS = {}


NEGATIVE_PROMPT = (
    "environment, scenery, blurry, low quality, distorted, deformed, "
    "text, watermark, multiple objects, extra limbs"
)


def prepare_sketch(raw: bytes, canvas_size: int = 1024, padding: int = 60) -> Image.Image:
    """Crop visible strokes and center them on a white SDXL-sized canvas."""
    with Image.open(io.BytesIO(raw)) as source:
        source.load()
        rgba = source.convert("RGBA")
        if "A" in source.getbands() and source.getchannel("A").getextrema() != (255, 255):
            alpha = rgba.getchannel("A")
            background = Image.new("RGBA", rgba.size, "white")
            background.alpha_composite(rgba)
            sketch = background.convert("RGB")
            bounds = alpha.point(lambda value: 255 if value > 10 else 0).getbbox()
        else:
            sketch = rgba.convert("RGB")
            difference = ImageChops.difference(sketch, Image.new("RGB", sketch.size, "white"))
            bounds = difference.convert("L").point(lambda value: 255 if value > 10 else 0).getbbox()

        if not bounds:
            raise ValueError("Lo sketch e vuoto")
        sketch = sketch.crop(bounds)
        sketch.thumbnail((canvas_size - 2 * padding, canvas_size - 2 * padding), Image.Resampling.LANCZOS)
        canvas = Image.new("RGB", (canvas_size, canvas_size), "white")
        canvas.paste(sketch, ((canvas_size - sketch.width) // 2, (canvas_size - sketch.height) // 2))
        return canvas


def scribble_tensor(sketch: Image.Image) -> torch.Tensor:
    """Make a white-on-black control map from dark strokes on white paper."""
    gray = np.asarray(sketch.convert("L"))
    lines = np.where(gray < 245, 255, 0).astype(np.uint8)
    rgb = np.repeat(lines[:, :, None], 3, axis=2).copy()
    return torch.from_numpy(rgb).unsqueeze(0).float() / 255.0


class Sketch2DService:
    def __init__(self):
        self.checkpoint_name = None
        self.controlnet_name = None
        self.model = self.clip = self.vae = self.controlnet = None
        self.background_removal_session = None

    def _neutralize_background(self, image: Image.Image) -> Image.Image:
        """Replace the generated background with a uniform white studio backdrop."""
        if self.background_removal_session is None:
            from services.background_removal import BackgroundRemover
            self.background_removal_session = BackgroundRemover()
        return self.background_removal_session.on_white(image)

    def _ensure_loaded(self):
        if COMFYUI_IMPORT_ERROR is not None:
            raise RuntimeError(f"{comfyui_not_found_message()} Dettaglio: {COMFYUI_IMPORT_ERROR}")
        checkpoint = os.getenv("SDXL_CHECKPOINT", "sdxl-base-1.0.safetensors")
        controlnet = os.getenv("SDXL_SCRIBBLE_CONTROLNET", "sdxl_scribble_controlnet.safetensors")
        if checkpoint not in folder_paths.get_filename_list("checkpoints"):
            raise RuntimeError(f"Checkpoint SDXL mancante in ComfyUI/models/checkpoints: {checkpoint}")
        if controlnet not in folder_paths.get_filename_list("controlnet"):
            raise RuntimeError(f"ControlNet Scribble mancante in ComfyUI/models/controlnet: {controlnet}")
        if self.checkpoint_name != checkpoint:
            self.model, self.clip, self.vae = NODE_CLASS_MAPPINGS["CheckpointLoaderSimple"]().load_checkpoint(checkpoint)
            self.checkpoint_name = checkpoint
        if self.controlnet_name != controlnet:
            self.controlnet = NODE_CLASS_MAPPINGS["ControlNetLoader"]().load_controlnet(controlnet)[0]
            self.controlnet_name = controlnet

    @torch.inference_mode()
    def generate(self, sketch_bytes, prompt, output_dir, strength=0.8,
                 start_percent=0.0, end_percent=0.9, steps=20, cfg=7.0,
                 seed=0):
        sketch = prepare_sketch(sketch_bytes)
        control_image = scribble_tensor(sketch)

        # Keep the input and the exact control map used for this generation.
        # A shared run ID prevents later requests in the same session from
        # overwriting earlier attempts.
        run_id = uuid.uuid4().hex
        output_dir = Path(output_dir)
        output_dir.mkdir(parents=True, exist_ok=True)
        sketch_path = output_dir / f"sketch_original_{run_id}.png"
        prepared_path = output_dir / f"sketch_prepared_{run_id}.png"
        control_path = output_dir / f"scribble_control_{run_id}.png"
        with Image.open(io.BytesIO(sketch_bytes)) as original:
            original.convert("RGBA").save(sketch_path, format="PNG")
        sketch.save(prepared_path, format="PNG")
        control_pixels = (control_image[0].numpy() * 255).astype(np.uint8)
        Image.fromarray(control_pixels).save(control_path, format="PNG")

        self._ensure_loaded()
        seed = seed or random.randint(0, 2**32 - 1)
        prompt_used = (
            f"Studio product photograph of {prompt.strip()}, physically plausible materials, "
            "centered single object, clean studio lighting, sharp focus, "
            "suitable for 3D reconstruction"
        )

        encode = NODE_CLASS_MAPPINGS["CLIPTextEncode"]()
        positive = encode.encode(self.clip, prompt_used)[0]
        negative = encode.encode(self.clip, NEGATIVE_PROMPT)[0]
        positive, negative = NODE_CLASS_MAPPINGS["ControlNetApplyAdvanced"]().apply_controlnet(
            positive, negative, self.controlnet, control_image,
            strength, start_percent, end_percent,
        )
        latent = NODE_CLASS_MAPPINGS["EmptyLatentImage"]().generate(1024, 1024, batch_size=1)[0]
        samples = NODE_CLASS_MAPPINGS["KSampler"]().sample(
            self.model, seed, steps, cfg, "dpmpp_2m", "karras",
            positive, negative, latent, denoise=1.0,
        )[0]
        decoded = NODE_CLASS_MAPPINGS["VAEDecode"]().decode(self.vae, samples)[0].detach()
        pixels = np.clip(decoded[0].cpu().numpy() * 255, 0, 255).astype(np.uint8)
        output_path = output_dir / f"sketch2d_{run_id}.png"
        self._neutralize_background(Image.fromarray(pixels)).save(output_path)
        metadata_path = output_dir / f"sketch2d_{run_id}.json"
        metadata_path.write_text(json.dumps({
            "prompt": prompt,
            "prompt_used": prompt_used,
            "seed": seed,
            "steps": steps,
            "cfg": cfg,
            "strength": strength,
            "start_percent": start_percent,
            "end_percent": end_percent,
            "checkpoint": self.checkpoint_name,
            "controlnet": self.controlnet_name,
            "control_coverage": float(np.mean(control_pixels[:, :, 0] > 0)),
            "background_removal_model": "u2net",
            "sketch_path": str(sketch_path),
            "prepared_sketch_path": str(prepared_path),
            "control_map_path": str(control_path),
            "image_path": str(output_path),
        }, ensure_ascii=False, indent=2), encoding="utf-8")
        artifacts = {
            "sketch_path": str(sketch_path),
            "prepared_sketch_path": str(prepared_path),
            "control_map_path": str(control_path),
            "metadata_path": str(metadata_path),
        }
        return str(output_path), prompt_used, artifacts
