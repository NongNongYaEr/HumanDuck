import json
import os
from pathlib import Path

import unreal


def props(obj, field):
    return obj.get_editor_property(field)


folder = os.environ["HUMANDUCK_MATERIAL_ROLE"]
report_path = Path(os.environ["HUMANDUCK_EYELASH_REPORT"])
styles = ("S_Sparse", "S_Fine", "S_Thin", "L_SlightCurl", "L_Curl", "L_ThickCurl")
face = unreal.load_asset(f"{folder}/SK_Face.SK_Face")
variants = {}
for number, style in enumerate(styles, 1):
    stock_name = f"Eyelashes_{style}_Binding"
    stock = unreal.load_asset(f"/MetaHumanCharacter/Optional/Grooms/Bindings/Eyelashes/{stock_name}.{stock_name}")
    if not isinstance(stock, unreal.GroomBindingAsset) or not isinstance(face, unreal.SkeletalMesh):
        raise RuntimeError(f"Unable to read stock binding and target face for {stock_name}.")
    fitted, error = unreal.HumanDuckOfflineAssemblyLibrary.prepare_creator_eyelash_groom(face, stock)
    if not fitted or error:
        raise RuntimeError(f"Fitting {stock_name}: {error}")
    groom = props(fitted, "groom")
    suffix = f"Eyelashes_{style}"
    binding_name = f"GB_HumanDuck_{suffix}"
    groom_name = f"G_HumanDuck_{suffix}"
    groups = props(fitted, "group_infos")
    stock_groom = props(stock, "groom")
    stock_groups = props(stock_groom, "hair_groups_info")
    roots = [props(group, "ren_root_count") for group in groups]
    stock_roots = [props(group, "ren_root_count") for group in props(stock, "group_infos")]
    if not stock_roots or not all(stock_roots):
        stock_roots = [props(group, "num_curves") for group in stock_groups]
    if (props(fitted, "target_skeletal_mesh") != face or props(fitted, "source_skeletal_mesh") is not None
            or fitted.get_path_name() != f"{folder}/{binding_name}.{binding_name}"
            or groom.get_path_name() != f"{folder}/{groom_name}.{groom_name}"
            or not roots or roots != stock_roots
            or any(props(group, "ren_lod_count") != 8 for group in groups)):
        raise RuntimeError(f"{stock_name} failed fitted binding validation. Expected strand roots {stock_roots}, got {roots}.")
    variants[str(number)] = {
        "style": style,
        "binding": fitted.get_path_name(),
        "groom": groom.get_path_name(),
        "roots": roots,
    }
packages = [value[role].split(".", 1)[0] for value in variants.values() for role in ("binding", "groom")]
report_path.write_text(json.dumps({"success": True, "eyelashGroomVariants": variants, "packages": packages}, indent=2),
                       encoding="utf-8")
