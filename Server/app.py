import os
import sys
import signal
import time
import traceback
import base64
import threading
import re
from functools import wraps
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent
if str(PROJECT_ROOT) not in sys.path:
    sys.path.insert(0, str(PROJECT_ROOT))


def _load_simple_env_file(env_path: Path) -> None:
    if not env_path.is_file():
        return

    for raw_line in env_path.read_text().splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue

        key, value = line.split("=", 1)
        key = key.strip()
        value = value.strip().strip('"').strip("'")
        if key and key not in os.environ:
            os.environ[key] = value


def _first_existing_path(*candidates: Path) -> Path | None:
    for candidate in candidates:
        if candidate and candidate.exists():
            return candidate
    return None


def _bootstrap_environment() -> None:
    _load_simple_env_file(PROJECT_ROOT / ".env")

    trellis_cache_dir = PROJECT_ROOT / "models" / "trellis_cache"
    os.environ.setdefault("TRELLIS2_CACHE_DIR", str(trellis_cache_dir))
    os.environ.setdefault("TRELLIS2_LOCAL_SNAPSHOT", str(trellis_cache_dir))

    hf_token = os.getenv("HF_TOKEN") or os.getenv("HUGGINGFACE_HUB_TOKEN")
    if hf_token:
        os.environ.setdefault("HF_TOKEN", hf_token)
        os.environ.setdefault("HUGGINGFACE_HUB_TOKEN", hf_token)

    os.environ.setdefault("TRELLIS2_PRELOAD", "1")


_bootstrap_environment()

from flask import Flask, request, jsonify, send_file
from utils.storage import RUNS_DIR, ensure_dirs, make_session_dir, save_base64_image
from services.image_service import ImageGenerationService
from services.sketch2d_service import Sketch2DService
from services.edit_service2 import InpaintService
from services.flux_fill_service import FluxFillService
#from services.edit_service import InpaintService
#wdsfrom services.edit_service_sdxl_inpaint import InpaintService
from services.sam2_service import SAM2SegmentationService
from services.model3d_service import Model3DGenerationService   
from services.neural_sketch_service import NeuralSketchService, sketch_input_to_obj
from services.neural_sketch_smoothing import smooth_generated_mesh as smooth_mesh_base
from services.neural_sketch_smoothing_safe import smooth_generated_mesh as smooth_mesh_custom
from services.hunyuan_texture_service import (
    resolve_mesh, resolve_image, save_reference_image, make_texture_dir,
)
from services.hunyuan21_texture_service import texture_mesh_21


app = Flask(__name__)
ensure_dirs()

# ComfyUI and TRELLIS share one GPU. Keep heavy requests from overlapping.
_gpu_request_lock = threading.Lock()

def serialized_gpu_request(view):
    @wraps(view)
    def wrapped(*args, **kwargs):
        with _gpu_request_lock:
            return view(*args, **kwargs)
    return wrapped

image_service  = ImageGenerationService()
sketch2d_service = Sketch2DService()
edit_service2  = InpaintService(shared_model_source=image_service)
flux_fill_service = FluxFillService()
#edit_service   = InpaintService() 
model3d_service = Model3DGenerationService()
sam2_service = SAM2SegmentationService()
neural_sketch_service = NeuralSketchService()

# Carica i modelli una sola volta
try:
    image_service.load_models(os.getenv("Z_IMAGE_CHECKPOINT"))
except Exception as e:
    print(f"[startup] Modelli immagine non caricati: {e}")

#try:
#    qwen_edit_service.load_models()
#except Exception as e:
#    print(f"[startup] Modello Qwen Inpaint non caricato: {e}")

#try:
#    edit_service.load_models(os.getenv("INPAINT_MODEL_ID"))
#except Exception as e:
#    print(f"[startup] Modello inpaint non caricato: {e}")

try:
    model3d_service.load_model()
except Exception as e:
    print(f"[startup] Modello 3D non caricato: {e}")


@app.after_request
def add_cors_headers(response):
    response.headers["Access-Control-Allow-Origin"] = "*"
    response.headers["Access-Control-Allow-Headers"] = "Content-Type, Authorization, X-Requested-With, Accept, Origin"
    response.headers["Access-Control-Allow-Methods"] = "GET,POST,OPTIONS"
    response.headers["Access-Control-Max-Age"] = "86400"
    return response


def public_file_url(path):
    try:
        relative_path = Path(path).resolve().relative_to(RUNS_DIR.resolve())
    except ValueError:
        return None
    return request.host_url.rstrip("/") + "/files/" + relative_path.as_posix()



def _coerce_bool(value, default=False):
    if value is None:
        return default
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        return value.strip().lower() in {"1", "true", "yes", "y", "on"}
    return bool(value)


def _schedule_auto_shutdown(timeout_seconds: int) -> None:
    if timeout_seconds <= 0:
        return

    def _stop_server() -> None:
        print(f"[app] Auto-shutdown dopo {timeout_seconds}s", flush=True)
        os.kill(os.getpid(), signal.SIGINT)

    timer = threading.Timer(timeout_seconds, _stop_server)
    timer.daemon = True
    timer.start()


@app.get("/health")
def health():
    return jsonify({"status": "ok"})


@app.get("/files/<path:relative_path>")
def get_file(relative_path):
    base_dir = RUNS_DIR.resolve()
    file_path = (base_dir / relative_path).resolve()
    if not file_path.is_file() or base_dir not in file_path.parents:
        return jsonify({"error": "File non trovato."}), 404
    return send_file(file_path)


@app.post("/generate-image")
@serialized_gpu_request
def generate_image():
    data = request.get_json(force=True)
    if not data.get("prompt"):
        return jsonify({"error": "Campo 'prompt' obbligatorio."}), 400

    session_dir = make_session_dir(data.get("session_id"))
    started_at = time.time()
    print(
        "[app] /generate-image start "
        f"session={Path(session_dir).name} prompt={data['prompt']!r}",
        flush=True,
    )
    try:
        output_path = image_service.generate(
            prompt=data["prompt"],
            negative_prompt=data.get("negative_prompt", "blurry, ugly, bad, background"),
            width=int(data.get("width", 1024)),
            height=int(data.get("height", 1024)),
            steps=int(data.get("steps", 9)),
            cfg=float(data.get("cfg", 1.0)),
            seed=int(data.get("seed", 0)),
            output_dir=session_dir,
        )
    except Exception as e:
        print(f"[app] /generate-image error after {time.time() - started_at:.1f}s: {e}", flush=True)
        return jsonify({"error": str(e)}), 500

    print(f"[app] /generate-image done after {time.time() - started_at:.1f}s: {output_path}", flush=True)
    return jsonify({
        "status": "ok",
        "image_path": output_path,
        "image_url": public_file_url(output_path),
    })


@app.post("/sketch-to-2d")
@serialized_gpu_request
def sketch_to_2d():
    data = request.get_json(silent=True) or {}
    sketch = data.get("sketch_base64") or data.get("image_base64") or data.get("image")
    if not isinstance(sketch, str) or not sketch:
        return jsonify({"error": "Campo 'sketch_base64' obbligatorio."}), 400
    prompt = data.get("prompt")
    if not isinstance(prompt, str) or not prompt.strip():
        return jsonify({"error": "Campo 'prompt' obbligatorio."}), 400

    try:
        strength = float(data.get("strength", 0.85))
        start_percent = float(data.get("start_percent", 0.0))
        end_percent = float(data.get("end_percent", 0.9))
        cfg = float(data.get("cfg", 7.0))
        steps = int(data.get("steps", 20))
        seed = int(data.get("seed", 0))
        if not (0 <= strength <= 1 and 0 <= start_percent < end_percent <= 1
                and 1 <= cfg <= 30 and 1 <= steps <= 100 and 0 <= seed < 2**32):
            raise ValueError("Parametri fuori intervallo")
        import binascii
        sketch_bytes = base64.b64decode(sketch.split(",", 1)[-1], validate=True)
        if not sketch_bytes:
            raise ValueError("Sketch vuoto")
    except (ValueError, TypeError, binascii.Error) as exc:
        return jsonify({"error": f"Input non valido: {exc}"}), 400

    if _coerce_bool(data.get("magic_enrich"), False):
        return jsonify({"error": "magic_enrich non e supportato senza un servizio Ollama."}), 400

    session_dir = make_session_dir(data.get("session_id"))
    started_at = time.time()
    try:
        output_path, prompt_used, artifacts = sketch2d_service.generate(
            sketch_bytes=sketch_bytes, prompt=prompt, output_dir=session_dir,
            strength=strength, start_percent=start_percent, end_percent=end_percent,
            cfg=cfg, steps=steps, seed=seed,
        )
    except (ValueError, OSError) as exc:
        return jsonify({"error": f"Sketch non valido: {exc}"}), 400
    except Exception as exc:
        print(f"[app] /sketch-to-2d error after {time.time() - started_at:.1f}s: {exc}", flush=True)
        return jsonify({"error": str(exc)}), 502

    result = {"status": "ok", "image_path": output_path,
              "image_url": public_file_url(output_path), "prompt_usato": prompt_used}
    for key, path in artifacts.items():
        result[key] = path
        result[key.replace("_path", "_url")] = public_file_url(path)
    if _coerce_bool(data.get("return_base64"), False):
        result["image_base64"] = base64.b64encode(Path(output_path).read_bytes()).decode("ascii")
    return jsonify(result)


@app.post("/edit-image")
@serialized_gpu_request
def edit_image():
    data = request.get_json(force=True)
    if not data.get("image_path"):
        return jsonify({"error": "Campo 'image_path' obbligatorio."}), 400
    if not data.get("prompt"):
        return jsonify({"error": "Campo 'prompt' obbligatorio."}), 400

    session_dir = make_session_dir(data.get("session_id"))

    mask_path = data.get("mask_path")
    if data.get("mask_base64"):
        mask_path = save_base64_image(data["mask_base64"], session_dir, "mask.png")
    if not mask_path:
        return jsonify({"error": "Serve 'mask_path' oppure 'mask_base64'."}), 400

    started_at = time.time()
    print(
        "[app] /edit-image start "
        f"session={Path(session_dir).name} image={data['image_path']!r} "
        f"mask={mask_path!r} prompt={data['prompt']!r}",
        flush=True,
    )
    try:
        inpaint_args = dict(
            image_path=data["image_path"],
            mask_path=mask_path,
            prompt=data["prompt"],
            negative_prompt=data.get(
                "negative_prompt",
                "blurry, ugly, bad, distorted, deformed, warped, resized, cropped, extra parts",
            ),
            seed=int(data.get("seed", 0)),
            steps=int(data.get("steps", 20)),
            cfg=float(data.get("cfg", 8.0)),
            denoise=float(data.get("denoise", 0.8)),
            mask_blur=float(data.get("mask_blur", 0.5)),
            mask_threshold=int(data.get("mask_threshold", 128)),
            grow_mask_by=int(data.get("grow_mask_by", data.get("mask_expand", 0))),
            invert_mask=_coerce_bool(data.get("invert_mask"), False),
            output_dir=session_dir,
        )
        output_path = edit_service2.inpaint(**inpaint_args)
    except Exception as e:
        print(f"[app] /edit-image error after {time.time() - started_at:.1f}s: {e}", flush=True)
        return jsonify({"error": str(e)}), 500

    print(f"[app] /edit-image done after {time.time() - started_at:.1f}s: {output_path}", flush=True)
    return jsonify({
        "status": "ok",
        "edited_image_path": output_path,
        "edited_image_url": public_file_url(output_path),
    })


@app.post("/edit-image-flux")
@serialized_gpu_request
def edit_image_flux():
    data = request.get_json(force=True)
    if not data.get("image_path"):
        return jsonify({"error": "Campo 'image_path' obbligatorio."}), 400
    if not data.get("prompt"):
        return jsonify({"error": "Campo 'prompt' obbligatorio."}), 400

    session_dir = make_session_dir(data.get("session_id"))
    mask_path = data.get("mask_path")
    if data.get("mask_base64"):
        mask_path = save_base64_image(
            data["mask_base64"], session_dir, "flux_input_mask.png"
        )
    if not mask_path:
        return jsonify({"error": "Serve 'mask_path' oppure 'mask_base64'."}), 400

    started_at = time.time()
    try:
        result = flux_fill_service.inpaint(
            image_path=data["image_path"],
            mask_path=mask_path,
            prompt=data["prompt"],
            output_dir=session_dir,
            steps=int(data.get("steps", 40)),
            guidance_scale=float(data.get("guidance_scale", 30.0)),
            seed=int(data.get("seed", 0)),
            mask_threshold=int(data.get("mask_threshold", 128)),
            grow_mask_by=int(data.get("grow_mask_by", data.get("mask_expand", 0))),
            invert_mask=_coerce_bool(data.get("invert_mask"), False),
        )
    except (ValueError, OSError) as exc:
        return jsonify({"error": str(exc)}), 400
    except Exception as exc:
        print(f"[app] /edit-image-flux error after {time.time() - started_at:.1f}s: {exc}", flush=True)
        traceback.print_exc()
        return jsonify({"error": str(exc)}), 502

    print(
        f"[app] /edit-image-flux done after {time.time() - started_at:.1f}s: "
        f"{result['edited_image_path']}",
        flush=True,
    )
    return jsonify({
        "status": "ok",
        "edited_image_path": result["edited_image_path"],
        "edited_image_url": public_file_url(result["edited_image_path"]),
        "raw_image_path": result["raw_image_path"],
        "raw_image_url": public_file_url(result["raw_image_path"]),
        "mask_used_path": result["mask_used_path"],
        "mask_used_url": public_file_url(result["mask_used_path"]),
        "seed": result["seed"],
        "prompt_used": result["prompt_used"],
        "grow_mask_by": result["grow_mask_by"],
    })


@app.post("/generate-3d")
@serialized_gpu_request
def generate_3d():
    data = request.get_json(force=True)
    if not data.get("image_path"):
        return jsonify({"error": "Campo 'image_path' obbligatorio."}), 400

    session_dir = make_session_dir(data.get("session_id"))
    try:
        model3d_path = model3d_service.generate_from_image(
            image_path=data["image_path"],
            output_dir=session_dir,
            prompt=data.get("prompt", ""),
        )
    except Exception as e:
        print(f"[app] /generate-3d error: {e}", flush=True)
        traceback.print_exc()
        return jsonify({"error": str(e)}), 500

    return jsonify({
        "status": "ok",
        "model3d_path": model3d_path,
        "model3d_url": public_file_url(model3d_path),
    })


@app.post("/sketch-3d-to-mesh")
@serialized_gpu_request
def sketch_3d_to_mesh():
    if request.content_length is not None and request.content_length > 16 * 1024 * 1024:
        return jsonify({"error": "La richiesta supera il limite di 16 MiB."}), 413
    if request.mimetype == "multipart/form-data":
        data = request.form
        uploaded_file = request.files.get("file")
    else:
        data = request.get_json(silent=True) or {}
        uploaded_file = None

    try:
        session_id = data.get("session_id")
        if session_id is not None and (
            not isinstance(session_id, str)
            or not re.fullmatch(r"[A-Za-z0-9_-]{1,80}", session_id)
        ):
            raise ValueError("'session_id' deve contenere 1-80 lettere, numeri, '_' o '-'.")
        obj_bytes = sketch_input_to_obj(data, uploaded_file)
        threshold = float(data.get("threshold", 0.6))
        margin = float(data.get("margin", 1.2))
        if not (0.05 <= threshold <= 0.95 and 1.05 <= margin <= 2.0):
            raise ValueError("'threshold' deve essere tra 0.05 e 0.95 e 'margin' tra 1.05 e 2.0.")
    except (ValueError, TypeError, OverflowError) as exc:
        return jsonify({"error": str(exc)}), 400

    session_dir = make_session_dir(session_id)
    started_at = time.time()
    try:
        model3d_service.unload_model()
        try:
            from services.comfyui_bootstrap import add_comfyui_to_path
            add_comfyui_to_path()
            from comfy import model_management
            model_management.unload_all_models()
        except Exception as exc:
            print(f"[app] ComfyUI unload before sketch inference skipped: {exc}", flush=True)
        result = neural_sketch_service.generate(obj_bytes, session_dir, threshold, margin)
    except Exception as exc:
        print(f"[app] /sketch-3d-to-mesh error after {time.time() - started_at:.1f}s: {exc}", flush=True)
        return jsonify({"error": str(exc)}), 502

    return jsonify({
        "status": "ok",
        "model3d_path": result["model3d_path"],
        "model3d_url": public_file_url(result["model3d_path"]),
        "sketch_path": result["sketch_path"],
        "sketch_url": public_file_url(result["sketch_path"]),
        "data_path": result["data_path"],
        "data_url": public_file_url(result["data_path"]) if result["data_path"] else None,
    })


@app.post("/smooth-sketch-mesh")
def smooth_sketch_mesh():
    data = request.get_json(silent=True) or {}
    try:
        smoothing_method = data.get("smoothing_method", "base")
        smoothers = {"base": smooth_mesh_base, "custom": smooth_mesh_custom}
        if not isinstance(smoothing_method, str) or smoothing_method not in smoothers:
            raise ValueError("'smoothing_method' deve essere 'base' o 'custom'.")
        smoothed_path = smoothers[smoothing_method](
            data.get("model3d_path"), data.get("fidelity", 0.4)
        )
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400
    except Exception as exc:
        print(f"[app] /smooth-sketch-mesh error: {exc}", flush=True)
        traceback.print_exc()
        return jsonify({"error": str(exc)}), 502
    return jsonify({
        "status": "ok",
        "smoothing_method": smoothing_method,
        "model3d_path": smoothed_path,
        "model3d_url": public_file_url(smoothed_path),
    })


@app.post("/texture-sketch-mesh")
@serialized_gpu_request
def texture_sketch_mesh():
    if request.content_length is not None and request.content_length > 17 * 1024 * 1024:
        return jsonify({"error": "La richiesta supera il limite di 17 MiB."}), 413
    data = request.get_json(silent=True) or {}
    try:
        mesh_path = resolve_mesh(data.get("model3d_path"))
        sources = [bool(data.get(key)) for key in ("image_path", "image_base64", "prompt")]
        if sum(sources) != 1:
            raise ValueError("Indica uno solo tra 'image_path', 'image_base64' e 'prompt'.")
        if data.get("image_path"):
            image_path = resolve_image(data["image_path"])
        else:
            image_path = None
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400

    output_dir = make_texture_dir(mesh_path)
    output_dir.mkdir(parents=True, exist_ok=True)
    started_at = time.time()
    try:
        if data.get("image_base64"):
            image_path = save_reference_image(data["image_base64"], output_dir)
        elif data.get("prompt"):
            if not isinstance(data["prompt"], str) or not data["prompt"].strip():
                raise ValueError("'prompt' deve essere testo non vuoto.")
            image_path = Path(image_service.generate(
                prompt=data["prompt"], output_dir=str(output_dir),
                seed=int(data.get("seed", 0)),
            ))
        model3d_service.unload_model()
        try:
            from comfy import model_management
            model_management.unload_all_models()
        except Exception as exc:
            print(f"[app] ComfyUI unload before texture skipped: {exc}", flush=True)
        output_path = texture_mesh_21(mesh_path, image_path, output_dir)
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400
    except Exception as exc:
        print(f"[app] /texture-sketch-mesh error after {time.time() - started_at:.1f}s: {exc}", flush=True)
        return jsonify({"error": str(exc)}), 502
    return jsonify({
        "status": "ok",
        "model3d_path": str(output_path),
        "model3d_url": public_file_url(output_path),
        "image_path": str(image_path),
        "image_url": public_file_url(image_path),
        "prepared_image_path": str(output_dir / "reference_prepared.png"),
        "prepared_image_url": public_file_url(output_dir / "reference_prepared.png"),
    })



@app.post("/segment-image")
@serialized_gpu_request
def segment_image():
    data = request.get_json(force=True)

    session_dir = make_session_dir(data.get("session_id"))

    image_path = data.get("image_path")
    if data.get("image_base64"):
        image_path = save_base64_image(data["image_base64"], session_dir, "sam2_input.png")
    if not image_path:
        return jsonify({"error": "Serve 'image_path' oppure 'image_base64'."}), 400

    points = data.get("points")
    if points is None and ("x" in data and "y" in data):
        points = [{"x": data["x"], "y": data["y"], "label": data.get("label", 1)}]

    if not points and not data.get("box"):
        return jsonify({"error": "Serve almeno 'points', oppure x/y, oppure 'box'."}), 400

    started_at = time.time()
    print(
        "[app] /segment-image start "
        f"session={Path(session_dir).name} image={image_path!r} "
        f"points={points!r} box={data.get('box')!r}",
        flush=True,
    )

    try:
        result = sam2_service.segment(
            image_path=image_path,
            points=points,
            box=data.get("box"),
            multimask_output=_coerce_bool(data.get("multimask_output"), True),
            mask_index=data.get("mask_index"),
            output_dir=session_dir,
            output_name=data.get("output_name", "mask.png"),
            invert_mask=_coerce_bool(data.get("invert_mask"), False),
            grow_mask_by=int(data.get("grow_mask_by", 3)),
            mask_blur=float(data.get("mask_blur", 0.0)),
            coordinates_normalized=_coerce_bool(data.get("coordinates_normalized"), False),
            selection_mode=data.get("selection_mode", "part"),
        )
    except Exception as e:
        print(f"[app] /segment-image error after {time.time() - started_at:.1f}s: {e}", flush=True)
        traceback.print_exc()
        return jsonify({"error": str(e)}), 500

    if _coerce_bool(data.get("return_base64"), False) and not result.get("mask_base64"):
        mask_bytes = Path(result["mask_path"]).read_bytes()
        result["mask_base64"] = base64.b64encode(mask_bytes).decode("utf-8")

    print(f"[app] /segment-image done after {time.time() - started_at:.1f}s: {result['mask_path']}", flush=True)
    return jsonify({
        "status": "ok",
        "mask_path": result["mask_path"],
        "mask_url": public_file_url(result["mask_path"]),
        "mask_base64": result.get("mask_base64"),
        "score": result.get("score"),
        "selected_mask_index": result.get("selected_mask_index"),
        "selection_mode": result.get("selection_mode"),
        "image_width": result.get("image_width"),
        "image_height": result.get("image_height"),
    })


if __name__ == "__main__":
    debug = os.getenv("FLASK_DEBUG", "0") == "1"
    port = int(os.getenv("PORT", "8081"))
    auto_shutdown_seconds = int(os.getenv("SERVER_AUTO_SHUTDOWN_SECONDS", "0"))
    _schedule_auto_shutdown(auto_shutdown_seconds)
    app.run(host="0.0.0.0", port=port, debug=debug)
