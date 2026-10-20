"""CLI used by /texture-sketch-mesh; loads only Hunyuan's paint model."""

import sys
import os
from pathlib import Path


def remove_background(image):
    """Use the existing U2Net ONNX checkpoint without importing broken CuPy/rembg."""
    model_dir = Path(os.getenv("U2NET_HOME", str(Path(__file__).resolve().parents[1] / "models" / "u2net")))
    model_path = model_dir / "u2net.onnx"
    if not model_path.is_file():
        print("U2Net model unavailable; using the original image", flush=True)
        return image.convert("RGB")

    import numpy as np
    import onnxruntime as ort
    from PIL import Image

    resized = image.convert("RGB").resize((320, 320), Image.Resampling.LANCZOS)
    pixels = np.asarray(resized, dtype=np.float32)
    pixels /= max(float(pixels.max()), 1.0)
    mean = np.array([0.485, 0.456, 0.406], dtype=np.float32)
    std = np.array([0.229, 0.224, 0.225], dtype=np.float32)
    tensor = ((pixels - mean) / std).transpose(2, 0, 1)[None]
    session = ort.InferenceSession(str(model_path), providers=["CPUExecutionProvider"])
    prediction = session.run(None, {session.get_inputs()[0].name: tensor})[0][0, 0]
    low, high = float(prediction.min()), float(prediction.max())
    if high <= low:
        return image.convert("RGB")
    mask = Image.fromarray(((prediction - low) / (high - low) * 255).astype(np.uint8))
    mask = mask.resize(image.size, Image.Resampling.LANCZOS)
    if mask.getextrema()[1] < 10:
        return image.convert("RGB")
    result = image.convert("RGBA")
    result.putalpha(mask)
    return result


def main():
    if len(sys.argv) != 4:
        raise SystemExit("Uso: hunyuan_texture_runner.py MESH IMMAGINE OUTPUT.glb")
    mesh_path, image_path, output_path = map(Path, sys.argv[1:])
    import trimesh
    from PIL import Image
    from hy3dgen.texgen import Hunyuan3DPaintPipeline

    mesh = trimesh.load(mesh_path, force="mesh", process=False)
    if not len(mesh.vertices) or not len(mesh.faces):
        raise ValueError("La mesh non contiene facce valide.")
    with Image.open(image_path) as source:
        image = source.convert("RGBA")
    if image.getextrema()[3] == (255, 255):
        image = remove_background(image)
    image.save(output_path.parent / "reference_prepared.png")
    pipeline = Hunyuan3DPaintPipeline.from_pretrained("tencent/Hunyuan3D-2")
    textured = pipeline(mesh, image)
    textured.export(output_path)


if __name__ == "__main__":
    main()
