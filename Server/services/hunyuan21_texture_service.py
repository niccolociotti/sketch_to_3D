"""Run Hunyuan3D-Paint 2.1 without changing the existing 2.0 service."""

import os
import subprocess
import sys
from pathlib import Path


PROJECT_ROOT = Path(__file__).resolve().parents[1]
HUNYUAN21_ROOT = PROJECT_ROOT / "Hunyuan3D-2.1"
PAINT_ROOT = HUNYUAN21_ROOT / "hy3dpaint"
DEPENDENCIES = PROJECT_ROOT / ".local-deps" / "hunyuan21"


def texture_mesh_21(mesh_path, image_path, output_dir):
    if not (PAINT_ROOT / "textureGenPipeline.py").is_file():
        raise RuntimeError("Repository Hunyuan3D-2.1 non presente nel progetto.")
    if not DEPENDENCIES.is_dir():
        raise RuntimeError("Dipendenze Hunyuan3D-2.1 non presenti in .local-deps/hunyuan21.")
    checkpoint = PAINT_ROOT / "ckpt" / "RealESRGAN_x4plus.pth"
    if not checkpoint.is_file():
        raise RuntimeError("Checkpoint RealESRGAN di Hunyuan3D-2.1 non presente.")

    output_dir.mkdir(parents=True, exist_ok=True)
    output_path = output_dir / "textured.glb"
    temp_dir = PROJECT_ROOT / ".tmp" / "hunyuan21"
    temp_dir.mkdir(parents=True, exist_ok=True)
    env = os.environ.copy()
    env["PYTHONPATH"] = os.pathsep.join(filter(None, [
        str(DEPENDENCIES),
        str(PAINT_ROOT),
        str(PAINT_ROOT / "custom_rasterizer"),
        env.get("PYTHONPATH", ""),
    ]))
    env["TMPDIR"] = str(temp_dir)
    env["HF_HOME"] = str(PROJECT_ROOT / "models" / "hunyuan21_hf")
    env["TORCH_HOME"] = str(PROJECT_ROOT / "models" / "hunyuan21_torch")
    env.setdefault("HF_HUB_DOWNLOAD_TIMEOUT", "120")
    result = subprocess.run(
        [sys.executable, str(PROJECT_ROOT / "scripts" / "hunyuan21_texture_runner.py"),
         str(mesh_path), str(image_path), str(output_path)],
        cwd=str(HUNYUAN21_ROOT), env=env, capture_output=True, text=True, timeout=1800,
    )
    if result.returncode or not output_path.is_file():
        raise RuntimeError((result.stderr or result.stdout)[-3000:] or "Hunyuan3D-2.1 non ha prodotto un GLB.")
    return output_path
