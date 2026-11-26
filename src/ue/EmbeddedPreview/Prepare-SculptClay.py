import unreal


PACKAGE = '/Game/HumanDuck'
NAME = 'M_HumanDuck_SculptClay'
EDITOR = unreal.MaterialEditingLibrary


def scalar(material, value, y):
    expression = EDITOR.create_material_expression(material, unreal.MaterialExpressionConstant, -220, y)
    expression.set_editor_property('r', value)
    return expression


def create_clay():
    path = f'{PACKAGE}/{NAME}'
    if unreal.EditorAssetLibrary.does_asset_exist(path):
        raise RuntimeError(f'Choose a fresh sculpt clay package: {path}')
    material = unreal.AssetToolsHelpers.get_asset_tools().create_asset(
        NAME, PACKAGE, unreal.Material, unreal.MaterialFactoryNew())
    if not material:
        raise RuntimeError(f'Could not create the sculpt clay material: {path}')

    material.set_editor_property('used_with_skeletal_mesh', True)
    material.set_editor_property('used_with_morph_targets', True)
    color = EDITOR.create_material_expression(material, unreal.MaterialExpressionConstant3Vector, -220, 0)
    color.set_editor_property('constant', unreal.LinearColor(.65, .65, .65, 1))
    properties = (
        (color, unreal.MaterialProperty.MP_BASE_COLOR),
        (scalar(material, .75, 120), unreal.MaterialProperty.MP_ROUGHNESS),
        (scalar(material, .035, 240), unreal.MaterialProperty.MP_EMISSIVE_COLOR),
    )
    for expression, property_id in properties:
        if not EDITOR.connect_material_property(expression, '', property_id):
            raise RuntimeError(f'Could not connect the sculpt clay material property {property_id}')
    errors = EDITOR.recompile_material(material)
    if errors:
        raise RuntimeError('Could not compile the sculpt clay material: ' + '; '.join(errors))
    if not all(material.get_editor_property(usage) for usage in ('used_with_skeletal_mesh', 'used_with_morph_targets')):
        raise RuntimeError(f'The sculpt clay material is missing skeletal mesh or morph target support: {path}')
    if not unreal.EditorAssetLibrary.save_loaded_asset(material):
        raise RuntimeError(f'Could not save the sculpt clay material: {path}')
    unreal.log(f'Saved {path} with skeletal mesh and morph target usage, base color 0.65, roughness 0.75, emissive 0.035')


create_clay()
