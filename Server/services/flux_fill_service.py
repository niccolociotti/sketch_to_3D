import gc
import os
import random
import uuid
from pathlib import Path

from PIL import Image, ImageFilter, ImageOps


DEFAULT_MODEL_ID = "black-forest-labs/FLUX.1-Fill-dev"


class FluxFillService:
    def __init__(self):
        project_root = Path(__file__).resolve().parents[1]
        default_hf_home = project_root.parent / "flux-fill-test" / "hf-cache"
        self.hf_home = Path(os.getenv("FLUX_FILL_HF_HOME", str(default_hf_home)))
        self.model_id = os.getenv("FLUX_FILL_MODEL_ID", DEFAULT_MODEL_ID)

    def _access_token(self):
        token_file = self.hf_home / "token"
        if token_file.is_file():
            return token_file.read_text().strip()
        return os.getenv("HF_TOKEN") or os.getenv("HUGGINGFACE_HUB_TOKEN")

    @staticmethod
    def _prepare_prompt(prompt):
        prompt = prompt.strip()
        if len(prompt.split()) > 5:
            return prompt
        return (
            "Photorealistic edit of the same image. Modify only the object or "
            f"part selected by the mask according to this instruction: {prompt}. "
            "Apply the change consistently across the entire visible selected "
            "area, including its edges, while preserving its shape, perspective, "
            "lighting, and all unmasked parts of the image."
        )

    @staticmethod
    def _load_mask(mask_path, image_size, threshold, grow_mask_by, invert_mask):
        with Image.open(mask_path) as source:
            if "A" in source.getbands() and source.getchannel("A").getextrema() != (255, 255):
                mask = source.getchannel("A")
            else:
                mask = source.convert("L")

        if mask.size != image_size:
            raise ValueError(
                f"La maschera deve avere le stesse dimensioni dell'immagine: "
                f"mask={mask.size}, image={image_size}."
            )
        if invert_mask:
            mask = ImageOps.invert(mask)
        mask = mask.point(lambda value: 255 if value >= threshold else 0).convert("L")
        if grow_mask_by:
            mask = mask.filter(ImageFilter.MaxFilter(grow_mask_by * 2 + 1))
        if mask.getbbox() is None:
            raise ValueError("La maschera non contiene pixel da modificare.")
        return mask

    def inpaint(
        self,
        image_path: str,
        mask_path: str,
        prompt: str,
        output_dir: str,
        steps: int = 40,
        guidance_scale: float = 30.0,
        seed: int = 0,
        mask_threshold: int = 128,
        grow_mask_by: int | None = None,
        invert_mask: bool = False,
    ) -> dict:
        if not prompt.strip():
            raise ValueError("Il prompt non può essere vuoto.")
        if not 1 <= steps <= 100:
            raise ValueError("steps deve essere tra 1 e 100.")
        if not 0 < guidance_scale <= 100:
            raise ValueError("guidance_scale deve essere tra 0 e 100.")
        if not 0 <= mask_threshold <= 255:
            raise ValueError("mask_threshold deve essere tra 0 e 255.")
        prompt_used = self._prepare_prompt(prompt)
        if grow_mask_by is None:
            grow_mask_by = 0
        if not 0 <= grow_mask_by <= 64:
            raise ValueError("grow_mask_by deve essere tra 0 e 64.")

        with Image.open(image_path) as source:
            image = source.convert("RGB")
        if image.width % 16 or image.height % 16:
            raise ValueError("FLUX Fill richiede dimensioni dell'immagine multiple di 16.")
        mask = self._load_mask(
            mask_path, image.size, mask_threshold, grow_mask_by, invert_mask
        )

        if seed == 0:
            seed = random.randint(1, 2**63 - 1)
        if not 1 <= seed < 2**63:
            raise ValueError("seed deve essere tra 0 e 2^63 - 1.")
        output_dir = Path(output_dir)
        output_dir.mkdir(parents=True, exist_ok=True)
        suffix = f"{seed}_{uuid.uuid4().hex[:8]}"
        used_mask_path = output_dir / f"flux_mask_{suffix}.png"
        raw_path = output_dir / f"flux_raw_{suffix}.png"
        output_path = output_dir / f"flux_inpainted_{suffix}.png"
        mask.save(used_mask_path)

        try:
            import torch
            from diffusers import FluxFillPipeline
        except ImportError as exc:
            raise RuntimeError(
                "FLUX Fill richiede torch, diffusers, transformers e accelerate."
            ) from exc
        if not torch.cuda.is_available():
            raise RuntimeError("FLUX Fill richiede una GPU CUDA.")

        pipe = None
        try:
            load_args = {
                "torch_dtype": torch.bfloat16,
                "cache_dir": str(self.hf_home / "hub"),
            }
            token = self._access_token()
            if token:
                load_args["token"] = token
            pipe = FluxFillPipeline.from_pretrained(self.model_id, **load_args)
            pipe.enable_model_cpu_offload()
            print(f"[flux-fill] Prompt inviato a FLUX: {prompt_used}", flush=True)
            with torch.inference_mode():
                generated = pipe(
                    prompt=prompt_used,
                    image=image,
                    mask_image=mask,
                    height=image.height,
                    width=image.width,
                    guidance_scale=guidance_scale,
                    num_inference_steps=steps,
                    max_sequence_length=512,
                    generator=torch.Generator("cpu").manual_seed(seed),
                ).images[0].convert("RGB")
            generated.save(raw_path)
            Image.composite(generated, image, mask).save(output_path)
        finally:
            if pipe is not None:
                del pipe
            gc.collect()
            torch.cuda.empty_cache()

        return {
            "edited_image_path": str(output_path),
            "raw_image_path": str(raw_path),
            "mask_used_path": str(used_mask_path),
            "seed": seed,
            "prompt_used": prompt_used,
            "grow_mask_by": grow_mask_by,
        }
