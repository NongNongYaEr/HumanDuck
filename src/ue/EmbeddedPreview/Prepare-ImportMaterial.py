"""Create the lit vertex-color material used for meshes supplied by the desktop editor."""
import unreal

tools = unreal.AssetToolsHelpers.get_asset_tools()
editor = unreal.MaterialEditingLibrary
material = tools.create_asset("M_HumanDuck_Imported", "/Game/HumanDuck", unreal.Material, unreal.MaterialFactoryNew())
if not material:
    raise RuntimeError("Could not create the imported-mesh material in the clean cook project.")
color = editor.create_material_expression(material, unreal.MaterialExpressionVertexColor, -240, 0)
if not editor.connect_material_property(color, "", unreal.MaterialProperty.MP_BASE_COLOR):
    raise RuntimeError("Could not connect vertex colors to the surface.")
material.set_editor_property("two_sided", True)
if editor.recompile_material(material) or not unreal.EditorAssetLibrary.save_loaded_asset(material):
    raise RuntimeError("Could not compile or save the lit imported-mesh material.")
