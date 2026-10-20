"""U2Net background removal without rembg's optional PyMatting/CuPy imports."""

import os
from pathlib import Path

import numpy as np
import onnxruntime as ort
import pooch
from PIL import Image


U2NET_URL = "https://github.com/danielgatis/rembg/releases/download/v0.0.0/u2net.onnx"
U2NET_HASH = "md5:60024c5c889badc19c04ad937298a77b"


class BackgroundRemover:
    def __init__(self):
        self.session = None

    def _ensure_session(self):
        if self.session is not None:
            return
        model_dir = Path(os.getenv("U2NET_HOME", "~/.u2net")).expanduser()
        model_path = pooch.retrieve(
            url=U2NET_URL, known_hash=U2NET_HASH, fname="u2net.onnx",
            path=model_dir, progressbar=True,
        )
        self.session = ort.InferenceSession(
            model_path, providers=["CPUExecutionProvider"]
        )

    def on_white(self, image: Image.Image) -> Image.Image:
        """Return a normal RGB photo with the subject on pure white."""
        self._ensure_session()
        rgb = image.convert("RGB")
        resized = rgb.resize((320, 320), Image.Resampling.LANCZOS)
        pixels = np.asarray(resized, dtype=np.float32) / 255.0
        mean = np.array((0.485, 0.456, 0.406), dtype=np.float32)
        std = np.array((0.229, 0.224, 0.225), dtype=np.float32)
        model_input = ((pixels - mean) / std).transpose(2, 0, 1)[None, ...]
        input_name = self.session.get_inputs()[0].name
        prediction = self.session.run(None, {input_name: model_input})[0][0, 0]
        low, high = float(prediction.min()), float(prediction.max())
        if high <= low:
            raise RuntimeError("U2Net ha restituito una maschera vuota")
        mask = ((prediction - low) / (high - low) * 255).astype(np.uint8)
        mask_image = Image.fromarray(mask, mode="L").resize(
            rgb.size, Image.Resampling.LANCZOS
        )
        return Image.composite(rgb, Image.new("RGB", rgb.size, "white"), mask_image)
