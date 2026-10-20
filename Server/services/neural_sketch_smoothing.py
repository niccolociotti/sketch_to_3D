"""Headless version of NeuralSketch2Surf's fidelity/smoothness export."""

import math
import uuid
from pathlib import Path

from utils.storage import RUNS_DIR


def _resolve_generated_mesh(mesh_path):
    if not isinstance(mesh_path, str) or not mesh_path:
        raise ValueError("'model3d_path' obbligatorio.")
    runs_root = RUNS_DIR.resolve()
    path = Path(mesh_path).resolve()
    try:
        path.relative_to(runs_root)
    except ValueError as exc:
        raise ValueError("La mesh deve trovarsi in runs/.") from exc
    if path.name != "sketch_recon.obj" or path.parent.name != "result":
        raise ValueError("Serve il model3d_path restituito da /sketch-3d-to-mesh.")
    sketch_path = path.parent.parent / "input" / "sketch.obj"
    if not path.is_file() or not sketch_path.is_file():
        raise ValueError("Mesh o sketch originale non trovato.")
    return path, sketch_path


def _read_sketch_vertices(sketch_path):
    import numpy as np

    vertices = []
    with sketch_path.open(encoding="utf-8") as file:
        for row in file:
            if row.startswith("v "):
                fields = row.split()
                vertices.append([float(value) for value in fields[1:4]])
    points = np.asarray(vertices, dtype=np.float64)
    if points.ndim != 2 or points.shape[1] != 3 or not np.isfinite(points).all():
        raise ValueError("Vertici dello sketch non validi.")
    return points


def smooth_generated_mesh(mesh_path, fidelity=0.4):
    """Blend the two smoothing states from smooth.py and export a repaired OBJ.

    The nearest sketch vertex substitutes igl.point_mesh_squared_distance on
    the vertex-only sketch used by the interactive script. Polyscope's optional
    manual transform is omitted because the Unity client controls placement.
    """
    import numpy as np
    import trimesh
    from scipy import sparse
    from scipy.spatial import cKDTree

    try:
        fidelity = float(fidelity)
    except (TypeError, ValueError) as exc:
        raise ValueError("'fidelity' deve essere un numero tra 0 e 1.") from exc
    if not math.isfinite(fidelity) or not 0 <= fidelity <= 1:
        raise ValueError("'fidelity' deve essere tra 0 e 1.")

    path, sketch_path = _resolve_generated_mesh(mesh_path)
    sketch_vertices = _read_sketch_vertices(sketch_path)
    mesh = trimesh.load(path, force="mesh", process=False)
    original = np.asarray(mesh.vertices, dtype=np.float64)
    faces = np.asarray(mesh.faces, dtype=np.int64)
    if not len(original) or not len(faces) or not np.isfinite(original).all():
        raise ValueError("La mesh originale non contiene triangoli validi.")

    edges = mesh.edges_unique
    n = len(original)
    rows = np.concatenate((edges[:, 0], edges[:, 1]))
    cols = np.concatenate((edges[:, 1], edges[:, 0]))
    adjacency = sparse.coo_matrix(
        (np.ones(len(rows), dtype=np.float64), (rows, cols)), shape=(n, n)
    ).tocsr()
    degree = np.asarray(adjacency.sum(axis=1)).ravel()
    degree[degree == 0] = 1.0
    neighbor_average = sparse.diags(1.0 / degree) @ adjacency
    nearest_indices = cKDTree(sketch_vertices).query(original)[1]
    targets = sketch_vertices[nearest_indices]

    def solve(kp, smoothing, iterations=100):
        positions = original.copy()
        for _ in range(iterations):
            positions = positions + smoothing * (neighbor_average @ positions - positions) + kp * (targets - positions)
        return positions

    smooth = solve(0.01, 0.6)
    faithful = solve(0.45, 0.1)
    blended = (1.0 - fidelity) * smooth + fidelity * faithful

    result = trimesh.Trimesh(vertices=blended, faces=faces, process=True)
    result.fill_holes()
    result.update_faces(result.nondegenerate_faces())
    result.update_faces(result.unique_faces())
    result.merge_vertices()
    result.fix_normals()
    result = trimesh.smoothing.filter_taubin(result, iterations=5)
    output_path = path.parent / f"sketch_smooth_{uuid.uuid4().hex}.obj"
    result.export(output_path)
    return str(output_path)
