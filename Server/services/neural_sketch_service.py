"""Adapter between VR stroke data and NeuralSketch2Surf's ONNX inference."""

import base64
import binascii
import math
import os
import subprocess
import uuid
from pathlib import Path


PROJECT_ROOT = Path(__file__).resolve().parents[1]
MAX_OBJ_BYTES = 8 * 1024 * 1024
MAX_VERTICES = 100_000


def _coordinate(value):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError("Ogni coordinata deve essere un numero finito.")
    number = float(value)
    if not math.isfinite(number):
        raise ValueError("Ogni coordinata deve essere un numero finito.")
    return number


def strokes_to_obj(strokes):
    """Serialize separate VR polylines without joining unrelated strokes."""
    if not isinstance(strokes, list) or not strokes:
        raise ValueError("'strokes' deve essere una lista non vuota di polilinee.")
    vertices = []
    lines = []
    for stroke in strokes:
        if isinstance(stroke, dict):
            stroke = stroke.get("points")
        if not isinstance(stroke, list) or len(stroke) < 2:
            raise ValueError("Ogni stroke deve avere almeno due punti.")
        indices = []
        for point in stroke:
            if isinstance(point, dict):
                point = [point.get("x"), point.get("y"), point.get("z")]
            if not isinstance(point, (list, tuple)) or len(point) != 3:
                raise ValueError("Ogni punto deve contenere x, y, z.")
            vertices.append(tuple(_coordinate(axis) for axis in point))
            indices.append(len(vertices))
            if len(vertices) > MAX_VERTICES:
                raise ValueError("Lo sketch supera il limite di 100000 punti.")
        lines.append(indices)
    if len(set(vertices)) < 2:
        raise ValueError("Lo sketch deve contenere almeno due punti distinti.")
    result = "".join(f"v {x:.9g} {y:.9g} {z:.9g}\n" for x, y, z in vertices)
    result += "".join("l " + " ".join(map(str, indices)) + "\n" for indices in lines)
    return result.encode("ascii")


def _validate_obj(raw):
    if not raw or len(raw) > MAX_OBJ_BYTES:
        raise ValueError("L'OBJ deve essere non vuoto e non superare 8 MiB.")
    try:
        content = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise ValueError("L'OBJ deve essere testo UTF-8.") from exc
    vertices = []
    edge_count = 0
    # Canonicalize the input: upstream's parser only needs vertices and lines.
    # This also rejects unsupported negative/relative OBJ indices.
    lines = []
    for row in content.splitlines():
        parts = row.strip().split()
        if not parts or parts[0] == "#":
            continue
        if parts[0] == "v":
            if len(parts) < 4:
                raise ValueError("Vertice OBJ incompleto.")
            try:
                vertices.append(tuple(_coordinate(float(axis)) for axis in parts[1:4]))
            except ValueError as exc:
                raise ValueError("Coordinate del vertice OBJ non valide.") from exc
            if len(vertices) > MAX_VERTICES:
                raise ValueError("Lo sketch supera il limite di 100000 vertici.")
        elif parts[0] == "l":
            if len(parts) < 3:
                raise ValueError("Una linea OBJ richiede almeno due vertici.")
            try:
                indices = [int(part.split("/")[0]) for part in parts[1:]]
            except ValueError as exc:
                raise ValueError("Indice di linea OBJ non valido.") from exc
            lines.append(indices)
            edge_count += len(indices) - 1
    if len(vertices) < 2 or not edge_count or len(set(vertices)) < 2:
        raise ValueError("L'OBJ deve contenere vertici e linee 3D.")
    if any(index < 1 or index > len(vertices) for line in lines for index in line):
        raise ValueError("Indice di linea OBJ fuori intervallo.")
    result = "".join(f"v {x:.9g} {y:.9g} {z:.9g}\n" for x, y, z in vertices)
    result += "".join("l " + " ".join(map(str, line)) + "\n" for line in lines)
    return result.encode("ascii")


def sketch_input_to_obj(data, uploaded_file=None):
    sources = sum((data.get("strokes") is not None, data.get("obj_base64") is not None,
                   data.get("obj_text") is not None, uploaded_file is not None))
    if sources != 1:
        raise ValueError("Fornire uno solo tra 'strokes', 'obj_base64', 'obj_text' o file OBJ.")
    if data.get("strokes") is not None:
        return strokes_to_obj(data["strokes"])
    if uploaded_file is not None:
        return _validate_obj(uploaded_file.read(MAX_OBJ_BYTES + 1))
    if data.get("obj_text") is not None:
        if not isinstance(data["obj_text"], str):
            raise ValueError("'obj_text' deve essere una stringa.")
        return _validate_obj(data["obj_text"].encode("utf-8"))
    encoded = data["obj_base64"]
    if not isinstance(encoded, str):
        raise ValueError("'obj_base64' deve essere una stringa.")
    try:
        raw = base64.b64decode(encoded.split(",", 1)[-1], validate=True)
    except binascii.Error as exc:
        raise ValueError("'obj_base64' non è Base64 valido.") from exc
    return _validate_obj(raw)


class NeuralSketchService:
    def __init__(self):
        self.repo_path = Path(os.getenv("NEURALSKETCH2SURF_PATH", PROJECT_ROOT.parent / "NeuralSketch2Surf")).expanduser().resolve()
        self.python = os.getenv("NEURALSKETCH2SURF_PYTHON", "python")
        self.model_path = Path(os.getenv("NEURALSKETCH2SURF_MODEL_PATH", self.repo_path / "checkpoints" / "S2V-Net.onnx")).expanduser().resolve()
        self.pythonpath = os.getenv("NEURALSKETCH2SURF_PYTHONPATH", "")
        self.library_path = os.getenv("NEURALSKETCH2SURF_LIBRARY_PATH", "")
        self.timeout = int(os.getenv("NEURALSKETCH2SURF_TIMEOUT", "180"))

    def generate(self, obj_bytes, output_dir, threshold=0.6, margin=1.2):
        if not (0.05 <= threshold <= 0.95):
            raise ValueError("'threshold' deve essere tra 0.05 e 0.95.")
        if not (1.05 <= margin <= 2.0):
            raise ValueError("'margin' deve essere tra 1.05 e 2.0.")
        script = self.repo_path / "inference_onnx.py"
        if not script.is_file():
            raise RuntimeError(f"NeuralSketch2Surf non trovato: {script}. Configurare NEURALSKETCH2SURF_PATH.")
        if not self.model_path.is_file():
            raise RuntimeError(f"Checkpoint NeuralSketch2Surf non trovato: {self.model_path}.")
        request_id = uuid.uuid4().hex
        request_dir = Path(output_dir) / f"neural_sketch_{request_id}"
        input_dir = request_dir / "input"
        result_dir = request_dir / "result"
        input_dir.mkdir(parents=True)
        result_dir.mkdir()
        sketch_path = input_dir / "sketch.obj"
        mesh_path = result_dir / "sketch_recon.obj"
        data_path = result_dir / "sketch_data.npz"
        sketch_path.write_bytes(obj_bytes)
        command = [self.python, str(script), "--model_path", str(self.model_path),
                   "--input_dir", str(input_dir), "--output_dir", str(result_dir),
                   "--threshold", str(threshold), "--img_size", "112", "--margin", str(margin)]
        process_env = os.environ.copy()
        if self.pythonpath:
            process_env["PYTHONPATH"] = os.pathsep.join(
                part for part in (self.pythonpath, process_env.get("PYTHONPATH", "")) if part
            )
        if self.library_path:
            process_env["LD_LIBRARY_PATH"] = os.pathsep.join(
                part for part in (self.library_path, process_env.get("LD_LIBRARY_PATH", "")) if part
            )
        try:
            completed = subprocess.run(command, cwd=self.repo_path, capture_output=True,
                                       text=True, timeout=self.timeout, check=False, env=process_env)
        except FileNotFoundError as exc:
            raise RuntimeError(f"Python NeuralSketch2Surf non trovato: {self.python}.") from exc
        except subprocess.TimeoutExpired as exc:
            raise RuntimeError(f"NeuralSketch2Surf ha superato il timeout di {self.timeout}s.") from exc
        if completed.returncode != 0:
            detail = (completed.stderr or completed.stdout).strip()[-2000:]
            raise RuntimeError(f"NeuralSketch2Surf è terminato con codice {completed.returncode}: {detail}")
        if not mesh_path.is_file() or mesh_path.stat().st_size == 0:
            raise RuntimeError("NeuralSketch2Surf non ha generato una mesh. Verificare lo sketch e la soglia.")
        return {"sketch_path": str(sketch_path), "model3d_path": str(mesh_path),
                "data_path": str(data_path) if data_path.is_file() else None}
