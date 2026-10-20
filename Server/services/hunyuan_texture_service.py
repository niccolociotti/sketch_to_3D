"""Run Hunyuan3D-Paint on an existing sketch mesh in an isolated process."""

import base64
import binascii
import os
import subprocess
import sys
import uuid
from pathlib import Path

from PIL import Image

from utils.storage import RUNS_DIR


PROJECT_ROOT = Path(__file__).resolve().parents[1]
HUNYUAN_ROOT = PROJECT_ROOT / "Hunyuan3D-2"
MAX_IMAGE_BYTES = 12 * 1024 * 1024


def _runs_file(raw_path, allowed_suffixes):
    if not isinstance(raw_path, str) or not raw_path:
        raise ValueError("Percorso del file obbligatorio.")
    path = Path(raw_path).resolve()
    if not path.is_relative_to(RUNS_DIR.resolve()) or not path.is_file():
        raise ValueError("Il file deve esistere dentro runs/.")
    if path.suffix.lower() not in allowed_suffixes:
        raise ValueError("Formato del file non supportato.")
    return path


def resolve_mesh(raw_path):
    path = _runs_file(raw_path, {".obj", ".glb"})
    if path.stat().st_size > 100 * 1024 * 1024:
        raise ValueError("La mesh supera 100 MiB.")
    return path


def resolve_image(raw_path):
    path = _runs_file(raw_path, {".png", ".jpg", ".jpeg", ".webp"})
    with Image.open(path) as image:
        image.verify()
    return path


def save_reference_image(raw_base64, output_dir):
    if not isinstance(raw_base64, str):
        raise ValueError("'image_base64' deve essere una stringa.")
    try:
        raw = base64.b64decode(raw_base64.split(",", 1)[-1], validate=True)
    except binascii.Error as exc:
        raise ValueError("Immagine base64 non valida.") from exc
    if not raw or len(raw) > MAX_IMAGE_BYTES:
        raise ValueError("L'immagine deve essere non vuota e non superare 12 MiB.")
    path = output_dir / "reference.png"
    try:
        from io import BytesIO
        with Image.open(BytesIO(raw)) as image:
            image.convert("RGB").save(path)
    except Exception as exc:
        raise ValueError("Il contenuto non è un'immagine valida.") from exc
    return path


def texture_mesh(mesh_path, image_path, output_dir):
    if not (HUNYUAN_ROOT / "hy3dgen" / "texgen" / "pipelines.py").is_file():
        raise RuntimeError("Repository Hunyuan3D-2 non presente nel progetto.")
    output_dir.mkdir(parents=True, exist_ok=True)
    output_path = output_dir / "textured.glb"
    env = os.environ.copy()
    env["PYTHONPATH"] = os.pathsep.join(filter(None, [
        str(HUNYUAN_ROOT),
        str(HUNYUAN_ROOT / "hy3dgen" / "texgen" / "custom_rasterizer"),
        env.get("PYTHONPATH", ""),
    ]))
    env.setdefault("HF_HOME", str(PROJECT_ROOT / "models" / "hunyuan_hf"))
    result = subprocess.run(
        [sys.executable, str(PROJECT_ROOT / "scripts" / "hunyuan_texture_runner.py"),
         str(mesh_path), str(image_path), str(output_path)],
        cwd=str(HUNYUAN_ROOT), env=env, capture_output=True, text=True, timeout=1800,
    )
    if result.returncode or not output_path.is_file():
        raise RuntimeError((result.stderr or result.stdout)[-3000:] or "Hunyuan non ha prodotto un GLB.")
    return output_path


def make_texture_dir(mesh_path):
    return mesh_path.parent / f"texture_{uuid.uuid4().hex}"
