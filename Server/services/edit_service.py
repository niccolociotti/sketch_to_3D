import os
import random
from pathlib import Path

import torch
from PIL import Image, ImageFilter, ImageOps
from diffusers import AutoPipelineForInpainting


class InpaintService:
    def __init__(self):
        self.pipe = None
        self.models_loaded = False

    def load_models(self, checkpoint=None):
        model_id = checkpoint or os.getenv(
            "INPAINT_MODEL_ID",
            "stable-diffusion-v1-5/stable-diffusion-inpainting",
        )

        dtype = torch.float16 if torch.cuda.is_available() else torch.float32
        device = "cuda" if torch.cuda.is_available() else "cpu"

        print(f"[InpaintService] Caricamento Diffusers inpaint: {model_id}", flush=True)

        self.pipe = AutoPipelineForInpainting.from_pretrained(
            model_id,
            torch_dtype=dtype,
            variant="fp16" if dtype == torch.float16 else None,
            safety_checker=None,
            requires_safety_checker=False,
        )

        self.pipe = self.pipe.to(device)

        if device == "cuda":
            try:
                self.pipe.enable_attention_slicing()
            except Exception as e:
                print(f"[InpaintService] attention_slicing non attivo: {e}", flush=True)

            try:
                self.pipe.enable_model_cpu_offload()
            except Exception as e:
                print(f"[InpaintService] cpu_offload non attivo: {e}", flush=True)

        self.models_loaded = True
        print(f"[InpaintService] Modello inpaint caricato su {device}", flush=True)

    def _ensure_loaded(self):
        if not self.models_loaded:
            self.load_models()

    def _prepare_image(self, image_path: str, size=None) -> Image.Image:
        image = Image.open(image_path).convert("RGB")

        if size:
            image = image.resize(size, Image.LANCZOS)

        return image

    def _prepare_mask(
        self,
        mask_path: str,
        image_size,
        invert_mask: bool = False,
        grow_mask_by: int = 8,
        mask_blur: float = 4.0,
        mask_threshold: int = 128,
        output_dir: str | None = None,
    ) -> Image.Image:
        """
        Convenzione Diffusers:
        bianco = area da modificare
        nero = area da preservare
        """
        mask = Image.open(mask_path).convert("L")
        mask = mask.resize(image_size, Image.NEAREST)

        if invert_mask:
            mask = ImageOps.invert(mask)

        mask = mask.point(lambda p: 255 if p >= mask_threshold else 0).convert("L")

        if grow_mask_by and grow_mask_by > 0:
            kernel_size = grow_mask_by * 2 + 1
            mask = mask.filter(ImageFilter.MaxFilter(kernel_size))

        if mask_blur and mask_blur > 0:
            mask = mask.filter(ImageFilter.GaussianBlur(radius=mask_blur))

        if output_dir:
            Path(output_dir).mkdir(parents=True, exist_ok=True)
            mask.save(os.path.join(output_dir, "debug_diffusers_mask.png"))

        return mask

    @torch.inference_mode()
    def inpaint(
        self,
        image_path: str,
        mask_path: str,
        prompt: str,
        negative_prompt: str = "blurry, low quality, artifacts, distorted, deformed, bad geometry",
        steps: int = 30,
        cfg: float = 7.5,
        seed: int = 0,
        denoise: float = 0.85,
        grow_mask_by: int = 8,
        mask_blur: float = 4.0,
        invert_mask: bool = False,
        mask_threshold: int = 128,
        output_dir: str = "/tmp/cg_pipeline/outputs",
    ) -> str:
        self._ensure_loaded()

        Path(output_dir).mkdir(parents=True, exist_ok=True)

        if seed == 0:
            seed = random.randint(0, 2**32 - 1)

        image = self._prepare_image(image_path)

        mask = self._prepare_mask(
            mask_path=mask_path,
            image_size=image.size,
            invert_mask=invert_mask,
            grow_mask_by=grow_mask_by,
            mask_blur=mask_blur,
            mask_threshold=mask_threshold,
            output_dir=output_dir,
        )

        generator = torch.Generator(
            device="cuda" if torch.cuda.is_available() else "cpu"
        ).manual_seed(seed)

        result = self.pipe(
            prompt=prompt,
            negative_prompt=negative_prompt,
            image=image,
            mask_image=mask,
            num_inference_steps=steps,
            guidance_scale=cfg,
            strength=denoise,
            generator=generator,
        ).images[0]

        out_path = os.path.join(output_dir, f"inpainted_{seed}.png")
        result.save(out_path)

        print(f"[InpaintService] Immagine salvata: {out_path}", flush=True)

        return out_path