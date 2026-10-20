"""Texture a mesh with Hunyuan3D-Paint 2.1 and export a PBR GLB."""

import sys
import types
from pathlib import Path


PROJECT_ROOT = Path(__file__).resolve().parents[1]
PAINT_ROOT = PROJECT_ROOT / "Hunyuan3D-2.1" / "hy3dpaint"


def main():
    if len(sys.argv) != 4:
        raise SystemExit("Uso: hunyuan21_texture_runner.py MESH IMMAGINE OUTPUT.glb")
    mesh_path, image_path, output_path = map(Path, sys.argv[1:])

    import numpy as np
    import trimesh
    from PIL import Image
    from trimesh.visual.material import PBRMaterial
    from torchvision.transforms import functional as torchvision_functional

    from hunyuan_texture_runner import remove_background

    # The upstream pipeline imports these for optional components that are not used here.
    sys.modules["torchvision.transforms.functional_tensor"] = torchvision_functional
    sys.modules["bpy"] = types.ModuleType("bpy")
    from textureGenPipeline import Hunyuan3DPaintConfig, Hunyuan3DPaintPipeline

    mesh = trimesh.load(mesh_path, force="mesh", process=False)
    if not len(mesh.vertices) or not len(mesh.faces):
        raise ValueError("La mesh non contiene facce valide.")
    with Image.open(image_path) as source:
        image = source.convert("RGBA")
    if image.getextrema()[3] == (255, 255):
        image = remove_background(image)
    prepared_path = output_path.parent / "reference_prepared.png"
    image.save(prepared_path)

    config = Hunyuan3DPaintConfig(max_num_view=6, resolution=512)
    config.realesrgan_ckpt_path = str(PAINT_ROOT / "ckpt" / "RealESRGAN_x4plus.pth")
    config.multiview_cfg_path = str(PAINT_ROOT / "cfgs" / "hunyuan-paint-pbr.yaml")
    pipeline = Hunyuan3DPaintPipeline(config)
    obj_path = output_path.with_suffix(".obj")
    pipeline(
        mesh_path=str(mesh_path), image_path=str(prepared_path),
        output_mesh_path=str(obj_path), use_remesh=False, save_glb=False,
    )

    textured = trimesh.load(obj_path, force="mesh", process=False)
    albedo = Image.open(output_path.with_suffix(".jpg")).convert("RGB")
    roughness = np.asarray(Image.open(output_path.with_name(output_path.stem + "_roughness.jpg")).convert("L"))
    metallic = np.asarray(Image.open(output_path.with_name(output_path.stem + "_metallic.jpg")).convert("L"))
    if roughness.shape != metallic.shape:
        raise ValueError("Le mappe PBR di Hunyuan3D-2.1 hanno dimensioni diverse.")
    packed = np.stack([np.full_like(roughness, 255), roughness, metallic], axis=-1)
    metallic_roughness = Image.fromarray(packed, "RGB")
    metallic_roughness.save(output_path.with_name("metallic_roughness.png"))
    textured.visual.material = PBRMaterial(
        name="Hunyuan3D-Paint-2.1", baseColorTexture=albedo,
        metallicRoughnessTexture=metallic_roughness,
        metallicFactor=1.0, roughnessFactor=1.0, doubleSided=True,
    )
    textured.export(output_path)
    print(f"Hunyuan3D-Paint 2.1: {output_path}", flush=True)


if __name__ == "__main__":
    main()
