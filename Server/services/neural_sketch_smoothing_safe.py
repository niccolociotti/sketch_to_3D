"""Conservative sketch-mesh smoothing that preserves reconstructed topology."""

import math
import uuid
from pathlib import Path

from utils.storage import RUNS_DIR


def _resolve_generated_mesh(mesh_path):
    if not isinstance(mesh_path, str) or not mesh_path:
        raise ValueError("'model3d_path' obbligatorio.")
    path = Path(mesh_path).resolve()
    try:
        path.relative_to(RUNS_DIR.resolve())
    except ValueError as exc:
        raise ValueError("La mesh deve trovarsi in runs/.") from exc
    if path.name != "sketch_recon.obj" or path.parent.name != "result":
        raise ValueError("Serve il model3d_path restituito da /sketch-3d-to-mesh.")
    sketch_path = path.parent.parent / "input" / "sketch.obj"
    if not path.is_file() or not sketch_path.is_file():
        raise ValueError("Mesh o sketch originale non trovato.")
    return path, sketch_path


def _read_sketch_segments(sketch_path):
    """Read stroke segments so attraction is to a curve, not an isolated sample."""
    import numpy as np

    vertices = []
    lines = []
    with sketch_path.open(encoding="utf-8") as file:
        for row in file:
            if row.startswith("v "):
                vertices.append([float(value) for value in row.split()[1:4]])
            elif row.startswith("l "):
                lines.append([int(value.split("/")[0]) - 1 for value in row.split()[1:]])
    points = np.asarray(vertices, dtype=np.float64)
    if points.ndim != 2 or points.shape[1] != 3 or not np.isfinite(points).all():
        raise ValueError("Vertici dello sketch non validi.")
    if not lines or any(len(line) < 2 or any(i < 0 or i >= len(points) for i in line) for line in lines):
        raise ValueError("Linee dello sketch non valide.")
    pairs = [(a, b) for line in lines for a, b in zip(line, line[1:]) if a != b]
    if not pairs:
        raise ValueError("Lo sketch non contiene segmenti validi.")
    starts = points[[a for a, _ in pairs]]
    ends = points[[b for _, b in pairs]]
    valid = np.einsum("ij,ij->i", ends - starts, ends - starts) > 0
    if not valid.any():
        raise ValueError("Lo sketch non contiene segmenti distinti.")
    return starts[valid], ends[valid]


def _nearest_segment_points(vertices, starts, ends):
    import numpy as np

    closest = np.empty_like(vertices)
    distance2 = np.full(len(vertices), np.inf)
    for start, end in zip(starts, ends):
        direction = end - start
        t = np.clip((vertices - start) @ direction / (direction @ direction), 0.0, 1.0)
        candidate = start + t[:, None] * direction
        delta = vertices - candidate
        candidate_distance2 = np.einsum("ij,ij->i", delta, delta)
        nearer = candidate_distance2 < distance2
        distance2[nearer] = candidate_distance2[nearer]
        closest[nearer] = candidate[nearer]
    return closest, np.sqrt(distance2)


def _invalid_faces(original, candidate, faces, scale):
    """Find previously valid triangles that flipped or lost almost all area."""
    import numpy as np

    before = np.cross(original[faces[:, 1]] - original[faces[:, 0]],
                      original[faces[:, 2]] - original[faces[:, 0]])
    after = np.cross(candidate[faces[:, 1]] - candidate[faces[:, 0]],
                     candidate[faces[:, 2]] - candidate[faces[:, 0]])
    before_area2 = np.einsum("ij,ij->i", before, before)
    after_area2 = np.einsum("ij,ij->i", after, after)
    valid = before_area2 > (scale * scale * 1e-10) ** 2
    return valid & ((np.einsum("ij,ij->i", before, after) <= 0)
                    | (after_area2 < before_area2 * 0.05))


def smooth_generated_mesh(mesh_path, fidelity=0.4):
    """Smooth visibly while retaining all faces and limiting shape changes."""
    import numpy as np
    import trimesh

    try:
        fidelity = float(fidelity)
    except (TypeError, ValueError) as exc:
        raise ValueError("'fidelity' deve essere un numero tra 0 e 1.") from exc
    if not math.isfinite(fidelity) or not 0 <= fidelity <= 1:
        raise ValueError("'fidelity' deve essere tra 0 e 1.")

    path, sketch_path = _resolve_generated_mesh(mesh_path)
    starts, ends = _read_sketch_segments(sketch_path)
    mesh = trimesh.load(path, force="mesh", process=False)
    original = np.asarray(mesh.vertices, dtype=np.float64)
    faces = np.asarray(mesh.faces, dtype=np.int64)
    if not len(original) or not len(faces) or not np.isfinite(original).all():
        raise ValueError("La mesh originale non contiene triangoli validi.")

    edges = mesh.edges_unique
    edge_lengths = np.linalg.norm(original[edges[:, 0]] - original[edges[:, 1]], axis=1)
    edge_lengths = edge_lengths[edge_lengths > 0]
    if not len(edge_lengths):
        raise ValueError("La mesh originale non contiene spigoli validi.")
    typical_edge = float(np.median(edge_lengths))
    diagonal = float(np.linalg.norm(np.ptp(original, axis=0)))

    _, distances = _nearest_segment_points(original, starts, ends)
    influence = np.clip(1.0 - distances / (3.0 * typical_edge), 0.0, 1.0)
    # Taubin keeps the broad shape. The zero-fidelity endpoint uses a stronger
    # Laplacian pass, so the slider has a visible effect instead of merely
    # changing the Taubin iteration count. Nearby strokes retain more of the
    # original surface as fidelity increases.
    smooth_weight = (1.0 - fidelity) ** 3
    displacement = np.zeros_like(original)
    if smooth_weight < 1.0:
        taubin_mesh = mesh.copy()
        iterations = round(50 - 25 * fidelity)
        trimesh.smoothing.filter_taubin(taubin_mesh, lamb=0.5, nu=0.51, iterations=iterations)
        taubin_delta = np.asarray(taubin_mesh.vertices, dtype=np.float64) - original
        taubin_delta *= (1.0 - 0.85 * fidelity * influence)[:, None]
        displacement += (1.0 - smooth_weight) * taubin_delta
    if smooth_weight > 0.0:
        laplacian_mesh = mesh.copy()
        trimesh.smoothing.filter_laplacian(
            laplacian_mesh, lamb=0.25, iterations=40, volume_constraint=False
        )
        displacement += smooth_weight * (np.asarray(laplacian_mesh.vertices, dtype=np.float64) - original)
    lengths = np.linalg.norm(displacement, axis=1)
    limit = min((3.0 + smooth_weight) * typical_edge, (0.025 + 0.01 * smooth_weight) * diagonal)
    positions = original + displacement * np.minimum(1.0, limit / np.maximum(lengths, 1e-12))[:, None]
    # Protect only vertices around fragile triangles. A global reduction would
    # make the whole smoothing imperceptible because of a few local defects.
    for _ in range(40):
        invalid = _invalid_faces(original, positions, faces, diagonal)
        if not invalid.any():
            break
        affected = np.unique(faces[invalid].ravel())
        positions[affected] = original[affected] + 0.5 * (positions[affected] - original[affected])
    else:
        raise ValueError("Lo smoothing deformerebbe i triangoli della mesh.")

    # Preserve topology: no face deletion or hole filling after smoothing.
    result = trimesh.Trimesh(vertices=positions, faces=faces, process=False)
    output_path = path.parent / f"sketch_smooth_{uuid.uuid4().hex}.obj"
    result.export(output_path)
    return str(output_path)
