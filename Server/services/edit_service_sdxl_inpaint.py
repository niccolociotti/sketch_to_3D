import os
import random
from pathlib import Path

import torch
from PIL import Image, ImageFilter, ImageOps


DEFAULT_MODEL_ID = "diffusers/stable-diffusion-xl-1.0-inpainting-0.1"
DEFAULT_TORCH_DTYPE_CUDA = torch.float16
DEFAULT_TORCH_DTYPE_OTHER = torch.float32


class InpaintService:
    def __init__(self):
        self.pipe = None
        self.device = None
        self.models_loaded = False

    def load_models(self, checkpoint=None):
        try:
            from diffusers import AutoPipelineForInpainting
        except ImportError as exc:
            raise RuntimeError(
                "diffusers non e installato. Installa sul server: "
                "pip install diffusers transformers accelerate safetensors"
            ) from exc

        model_id = checkpoint or DEFAULT_MODEL_ID

        self.device = self._pick_device()
        torch_dtype = self._pick_dtype(self.device)

        kwargs = {
            "torch_dtype": torch_dtype,
            "use_safetensors": True,
        }

        self.pipe = AutoPipelineForInpainting.from_pretrained(model_id, **kwargs)

        self.pipe.to(self.device)

        if hasattr(self.pipe, "enable_attention_slicing"):
            self.pipe.enable_attention_slicing()

        self.models_loaded = True
        print(
            f"[SDXLInpaintService] Modello caricato: {model_id} "
            f"device={self.device} dtype={torch_dtype}",
            flush=True,
        )

    def _ensure_loaded(self):
        if not self.models_loaded:
            self.load_models()

    def _pick_device(self):
        if torch.cuda.is_available():
            return "cuda"
        if hasattr(torch.backends, "mps") and torch.backends.mps.is_available():
            return "mps"
        return "cpu"

    def _pick_dtype(self, device):
        if device == "cuda":
            return DEFAULT_TORCH_DTYPE_CUDA
        return DEFAULT_TORCH_DTYPE_OTHER

    def _resize_to_multiple_of_8(self, image):
        width, height = image.size
        target_width = max(8, width - (width % 8))
        target_height = max(8, height - (height % 8))
        if (target_width, target_height) == image.size:
            return image
        return image.resize((target_width, target_height), Image.LANCZOS)

    def _make_odd_kernel_size(self, radius):
        radius = max(0, int(radius))
        return radius * 2 + 1

    def _load_mask(
        self,
        mask_path,
        image_size,
        invert_mask=False,
        grow_mask_by=0,
        mask_blur=1.0,
        mask_threshold=128,
    ):
        raw_mask = Image.open(mask_path)
        if "A" in raw_mask.getbands():
            alpha = raw_mask.getchannel("A")
            if alpha.getextrema() != (255, 255):
                mask = alpha
            else:
                mask = raw_mask.convert("L")
        else:
            mask = raw_mask.convert("L")

        mask = mask.resize(image_size, Image.NEAREST)

        if invert_mask:
            mask = ImageOps.invert(mask)

        mask = mask.point(lambda p: 255 if p >= mask_threshold else 0).convert("L")

        if grow_mask_by and grow_mask_by > 0:
            mask = mask.filter(ImageFilter.MaxFilter(self._make_odd_kernel_size(grow_mask_by)))

        if mask_blur and mask_blur > 0:
            mask = mask.filter(ImageFilter.GaussianBlur(radius=mask_blur))

        return mask

    def _composite_result(self, original_image, generated_image, blend_mask):
        if original_image.size != generated_image.size:
            original_image = original_image.resize(generated_image.size, Image.LANCZOS)
        if blend_mask.size != generated_image.size:
            blend_mask = blend_mask.resize(generated_image.size, Image.LANCZOS)
        return Image.composite(generated_image, original_image, blend_mask)

    def _mask_stats(self, mask):
        hard_mask = mask.point(lambda p: 255 if p >= 128 else 0).convert("L")
        histogram = hard_mask.histogram()
        white_pixels = histogram[255]
        total_pixels = hard_mask.width * hard_mask.height
        white_percent = (white_pixels * 100.0 / total_pixels) if total_pixels else 0.0
        return hard_mask.getbbox(), white_percent

    def _normalize_legacy_defaults(self, steps, cfg, denoise, grow_mask_by, mask_blur):
        """
        app.py was tuned for the old Z-Image masked pipeline. When the endpoint
        sends those legacy defaults, use safer defaults for SDXL inpainting.
        Very weak values are raised because SDXL inpainting barely follows the
        prompt with low guidance or too few steps.
        """
        steps = int(steps)
        cfg = float(cfg)
        denoise = float(denoise)
        grow_mask_by = int(grow_mask_by)
        mask_blur = float(mask_blur)

        if steps < 30:
            steps = 30
        if cfg < 5.0:
            cfg = 7.0
        if denoise < 0.4:
            denoise = 0.85
        if grow_mask_by >= 8:
            grow_mask_by = 0
        if mask_blur > 1.5:
            mask_blur = 1.0
        return steps, cfg, denoise, grow_mask_by, mask_blur

    @torch.inference_mode()
    def inpaint(
        self,
        image_path: str,
        mask_path: str,
        prompt: str,
        negative_prompt: str = "blurry, ugly, bad, artifacts, distorted",
        steps: int = 30,
        cfg: float = 7.0,
        seed: int = 0,
        denoise: float = 0.55,
        grow_mask_by: int = 0,
        mask_blur: float = 1.0,
        invert_mask: bool = False,
        mask_threshold: int = 128,
        output_dir: str = "/tmp/cg_pipeline/outputs",
    ) -> str:
        self._ensure_loaded()
        Path(output_dir).mkdir(parents=True, exist_ok=True)

        steps, cfg, denoise, grow_mask_by, mask_blur = self._normalize_legacy_defaults(
            steps,
            cfg,
            denoise,
            grow_mask_by,
            mask_blur,
        )

        if seed == 0:
            seed = random.randint(0, 18_446_744_073_709_551_615)

        original_image = Image.open(image_path).convert("RGB")
        original_size = original_image.size
        input_image = self._resize_to_multiple_of_8(original_image)

        mask = self._load_mask(
            mask_path=mask_path,
            image_size=input_image.size,
            invert_mask=invert_mask,
            grow_mask_by=grow_mask_by,
            mask_blur=mask_blur,
            mask_threshold=mask_threshold,
        )
        mask_bbox, mask_percent = self._mask_stats(mask)
        print(
            "[SDXLInpaintService] Inpaint params "
            f"steps={steps} cfg={cfg} denoise={denoise} "
            f"grow_mask_by={grow_mask_by} mask_blur={mask_blur} "
            f"mask_bbox={mask_bbox} mask_white={mask_percent:.2f}%",
            flush=True,
        )

        generator_device = "cpu" if self.device == "mps" else self.device
        generator = torch.Generator(device=generator_device).manual_seed(seed)

        result = self.pipe(
            prompt=prompt,
            negative_prompt=negative_prompt,
            image=input_image,
            mask_image=mask,
            strength=max(0.0, min(1.0, float(denoise))),
            guidance_scale=float(cfg),
            num_inference_steps=int(steps),
            generator=generator,
            width=input_image.width,
            height=input_image.height,
        ).images[0].convert("RGB")

        final_image = self._composite_result(input_image, result, mask)
        if final_image.size != original_size:
            final_image = final_image.resize(original_size, Image.LANCZOS)

        out_path = os.path.join(output_dir, f"inpainted_{seed}.png")
        final_image.save(out_path)

        print(f"[SDXLInpaintService] Immagine salvata: {out_path}", flush=True)
        return out_path
