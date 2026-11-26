"""Render a prepared HumanDuck character with the local Unreal Editor's Lumen renderer."""

import hashlib
import json
import math
import os
from pathlib import Path
import re
from runpy import run_path
import struct
import time
import traceback
from typing import NamedTuple

import unreal

PROJECT_CONTENT = run_path(str(Path(__file__).with_name('HumanDuckProjectContent.py')))
ASSEMBLY_CACHE = Path(__file__).absolute().parent.parent / 'LumenAssemblyCache'
ASSEMBLY_HOST = re.compile(r'HumanDuck-Lumen-([0-9A-F]{24})\Z')
ASSEMBLY_KEY = re.compile(r'[0-9A-F]{64}\Z')


OUTPUT = Path(os.environ['HUMANDUCK_LUMEN_OUTPUT'])
REQUEST = Path(os.environ['HUMANDUCK_LUMEN_REQUEST'])
LIVE = os.environ.get('HUMANDUCK_LUMEN_LIVE') == '1'
DEFAULT_LEVEL = '/Game/HumanDuck/AcceptanceLevel'
CREATOR_ENVIRONMENT_ROOT = '/MetaHumanCharacter/LightingEnvironments/'
CREATOR_ENVIRONMENTS = {'Studio', 'Split', 'Fireside', 'Moonlight', 'Tungsten', 'Portrait', 'RedLantern', 'TextureBooth'}
INITIAL_SETTINGS = {
    'r.ForwardShading': 0,
    'r.DynamicGlobalIlluminationMethod': 1,
    'r.ReflectionMethod': 1,
    'r.RayTracing': 1,
    'r.SkinCache.CompileShaders': 1,
    'r.GenerateMeshDistanceFields': 0,
    'r.Lumen.HardwareRayTracing': 1,
}
LUMEN_SWITCHES = {
    'r.RayTracing.Enable': 1,
    'r.Lumen.DiffuseIndirect.Allow': 1,
    'r.Lumen.Reflections.Allow': 1,
    'r.Lumen.ScreenProbeGather.ScreenTraces': 0,
    'r.Lumen.Reflections.ScreenTraces': 0,
}
LOCAL_EXPOSURE_CVARS = {
    'r.DefaultFeature.AutoExposure': 0,
    'r.DefaultFeature.AutoExposure.Bias': 0.0,
    'r.EyeAdaptationQuality': 0,
    'r.ExposureOffset': 0.0,
}
CREATOR_STAGE_COMMANDS = ('sg.EffectsQuality 3', 'ShowFlag.Tonemapper 1', 'ShowFlag.DepthOfField 1',
                          'ShowFlag.DynamicShadows 1', 'ShowFlag.SubsurfaceScattering 1', 'ShowFlag.TemporalAA 1',
                          'r.Lumen.ScreenProbeGather.ScreenTraces 1', 'r.Lumen.Reflections.ScreenTraces 1')
REPORT = {'schema_version': 1, 'success': False, 'error': None, 'warnings': [],
          'engine_version': unreal.SystemLibrary.get_engine_version()}
STATE = {'phase': 'setup', 'next': time.monotonic() + 2, 'started': time.monotonic(), 'in_tick': False}


def number(value, field, minimum, maximum):
    if type(value) not in (int, float) or not math.isfinite(value) or not minimum <= value <= maximum:
        raise ValueError(f'{field} must be a number between {minimum} and {maximum}.')
    return float(value)


def triplet(value, field, minimum=-1000000, maximum=1000000):
    if not isinstance(value, list) or len(value) != 3:
        raise ValueError(f'{field} must contain three numbers.')
    return [number(item, field, minimum, maximum) for item in value]


def rotation_from(value):
    pitch, yaw, roll = triplet(value, 'rotation_deg', -36000, 36000)
    return unreal.Rotator(pitch=pitch, yaw=yaw, roll=roll)


def view_rotation(location, target):
    if (target - location).length() < 0.01:
        raise ValueError('The camera position and target must be distinct.')
    return unreal.MathLibrary.find_look_at_rotation(location, target)


def parse_camera(view, size):
    if not isinstance(view, dict):
        raise ValueError('The render request requires a camera object.')
    location = unreal.Vector(*triplet(view.get('position_cm'), 'camera.position_cm'))
    target = unreal.Vector(*triplet(view.get('target_cm'), 'camera.target_cm'))
    rotation = view_rotation(location, target)
    if view.get('rotation_deg') is not None:
        rotation = rotation_from(view['rotation_deg'])
    vertical = number(view.get('vertical_fov_degrees'), 'camera.vertical_fov_degrees', .01, 179.9)
    horizontal = math.degrees(2 * math.atan(math.tan(math.radians(vertical) / 2) * size[0] / size[1]))
    if horizontal > 170.02:
        raise ValueError('The chosen aspect ratio and vertical FOV require more than 170 degrees of horizontal FOV.')
    mirror = view.get('mirror_horizontally', False)
    if type(mirror) is not bool:
        raise ValueError('camera.mirror_horizontally must be true or false.')
    near = view.get('near_clip_cm')
    if near is not None:
        near = number(near, 'camera.near_clip_cm', .00001, 100000)
    if view.get('far_clip_cm') is not None:
        number(view['far_clip_cm'], 'camera.far_clip_cm', .01, 10000000)
    return location, target, rotation, min(horizontal, 170), vertical, near, mirror


def linear_color(value, field):
    srgb = triplet(value, field, 0, 1)
    linear = [c / 12.92 if c <= .04045 else ((c + .055) / 1.055) ** 2.4 for c in srgb]
    return unreal.LinearColor(*linear, 1.0)


def command(text):
    unreal.SystemLibrary.execute_console_command(STATE['world'], text)


def read_stage(stage, has_blueprint):
    if not isinstance(stage, dict) or not isinstance(stage.get('lighting'), dict):
        raise ValueError('The render stage requires a lighting object.')
    lighting = stage['lighting']
    creator = lighting.get('creator_environment')
    lights = lighting.get('lights')
    if creator is None:
        if lights is None and isinstance(lighting.get('directional'), list):
            lights = [dict(light, type='directional') for light in lighting['directional']]
        if not isinstance(lights, list) or not 1 <= len(lights) <= 32:
            raise ValueError('The render requires one to 32 light descriptions.')
    else:
        if not isinstance(creator, str) or creator not in CREATOR_ENVIRONMENTS:
            raise ValueError('Unknown stock MetaHuman Creator lighting environment.')
        if not has_blueprint or lights != []:
            raise ValueError('A Creator environment requires an isolated character blueprint and no reconstructed lights.')
        number(lighting.get('camera_yaw_degrees', 0), 'lighting.camera_yaw_degrees', -180, 180)
        number(lighting.get('yaw_degrees'), 'lighting.yaw_degrees', -270, 270)
    warnings = lighting.get('warnings', [])
    if not isinstance(warnings, list) or any(not isinstance(warning, str) for warning in warnings):
        raise ValueError('lighting.warnings must be a list of text entries.')
    background = stage.get('background_srgb')
    floor = stage.get('floor_srgb', background)
    for field, value in (('background_srgb', background), ('floor_srgb', floor)):
        if value is not None:
            triplet(value, field, 0, 1)
    return dict(lighting=dict(lighting, lights=lights, warnings=warnings),
                exposure_ev=number(stage.get('exposure_ev'), 'exposure_ev', -12, 12),
                background_srgb=background, floor_srgb=floor)


def capture_settings():
    expected = INITIAL_SETTINGS | LUMEN_SWITCHES
    if 'creator_environment' in REPORT:
        expected |= {'r.Lumen.ScreenProbeGather.ScreenTraces': 1, 'r.Lumen.Reflections.ScreenTraces': 1,
                     'sg.EffectsQuality': 3, 'r.AntiAliasingMethod': 2}
    actual = {name: unreal.SystemLibrary.get_console_variable_int_value(name) for name in expected}
    REPORT['renderer_settings'] = actual
    failed = [f'{name}={actual[name]} (expected {value})' for name, value in expected.items() if actual[name] != value]
    if failed:
        raise RuntimeError('Unreal could not enable hardware Lumen: ' + ', '.join(failed))


def optional_asset(light, key, expected_class):
    path = light.get(key)
    if path is None:
        return None
    if not isinstance(path, str) or not path.startswith('/') or len(path) > 512:
        raise ValueError(f'Invalid Unreal asset path in {key}.')
    asset = unreal.load_asset(path)
    if not isinstance(asset, expected_class):
        REPORT['warnings'].append(f'{light.get("name", light["type"])}: unavailable {key} {path}.')
        return None
    return asset


def add_light(actors, spec):
    if not isinstance(spec, dict):
        raise ValueError('Each light must be a JSON object.')
    types = {'directional': (unreal.DirectionalLight, unreal.DirectionalLightComponent),
             'point': (unreal.PointLight, unreal.PointLightComponent),
             'spot': (unreal.SpotLight, unreal.SpotLightComponent),
             'rect': (unreal.RectLight, unreal.RectLightComponent),
             'sky': (unreal.SkyLight, unreal.SkyLightComponent)}
    kind = spec.get('type')
    if kind not in types:
        raise ValueError('Unsupported Unreal light type.')
    location = unreal.Vector(*triplet(spec.get('position_cm', [0, 0, 0]), 'light.position_cm'))
    if spec.get('rotation_deg') is not None:
        rotation = rotation_from(spec['rotation_deg'])
    elif spec.get('direction') is not None:
        direction = unreal.Vector(*triplet(spec['direction'], 'light.direction'))
        if direction.length() < .00001:
            raise ValueError('Light direction cannot be zero.')
        rotation = unreal.MathLibrary.find_look_at_rotation(unreal.Vector(0, 0, 0), direction)
    elif kind in ('directional', 'spot', 'rect'):
        raise ValueError(f'A {kind} light requires a direction or rotation.')
    else:
        rotation = unreal.Rotator()
    actor_type, component_type = types[kind]
    actor = actors.spawn_actor_from_class(actor_type, location, rotation, transient=True)
    if actor is None:
        raise RuntimeError(f'Could not create a {kind} light.')
    if LIVE:
        STATE.setdefault('stage_actors', []).append(actor)
    actor.set_actor_label(str(spec.get('name', kind))[:100])
    light = actor.get_component_by_class(component_type)
    light.set_mobility(unreal.ComponentMobility.MOVABLE)
    color = linear_color(spec.get('color_srgb', [1, 1, 1]), 'light.color_srgb')
    intensity = number(spec.get('intensity', spec.get('intensity_lux')), 'light.intensity', 0, 100000000)
    if kind in ('point', 'spot', 'rect'):
        units = spec.get('units', 'candelas')
        if units not in ('unitless', 'candelas', 'lumens', 'ev', 'nits'):
            raise ValueError(f'Unsupported light intensity unit {units!r} for {kind}.')
        light.set_intensity_units(getattr(unreal.LightUnits, units.upper()))
    light.set_intensity(intensity)
    shadows = spec.get('cast_shadows', True)
    if type(shadows) is not bool:
        raise ValueError('light.cast_shadows must be true or false.')
    light.set_cast_shadows(shadows)
    shadow_samples = spec.get('ray_traced_shadow_samples')
    if shadow_samples is not None:
        if kind != 'rect' or not shadows or type(shadow_samples) is not int or not 1 <= shadow_samples <= 16:
            raise ValueError('Ray-traced shadow samples require a shadow-casting rect light and an integer from 1 to 16.')
        shadow_mode = unreal.CastRayTracedShadow.ENABLED
        light.set_cast_raytraced_shadows(shadow_mode)
        light.set_samples_per_pixel(shadow_samples)
        if light.get_editor_property('cast_raytraced_shadow') != shadow_mode or light.get_editor_property('samples_per_pixel') != shadow_samples:
            raise RuntimeError('Unreal did not apply the studio area shadow settings.')
    indirect = spec.get('indirect_lighting_intensity')
    if indirect is not None:
        light.set_indirect_lighting_intensity(number(indirect, 'light.indirect_lighting_intensity', 0, 100))
    if kind == 'sky':
        light.set_light_color(color)
        cubemap = optional_asset(spec, 'cubemap', unreal.TextureCube)
        if cubemap is not None:
            light.set_editor_property('source_type', unreal.SkyLightSourceType.SLS_SPECIFIED_CUBEMAP)
            light.set_cubemap(cubemap)
            if spec.get('rotation_deg') is not None:
                light.set_source_cubemap_angle(rotation.yaw % 360)
        light.recapture_sky()
        return actor

    light.set_light_color(color, True)
    if spec.get('temperature_kelvin') is not None:
        light.set_temperature(number(spec['temperature_kelvin'], 'light.temperature_kelvin', 1000, 15000))
        light.set_use_temperature(True)
    function = optional_asset(spec, 'light_function_material', unreal.MaterialInterface)
    if function is not None:
        light.set_light_function_material(function)
    if kind in ('point', 'spot', 'rect') and spec.get('attenuation_radius_cm') is not None:
        light.set_attenuation_radius(number(spec['attenuation_radius_cm'], 'light.attenuation_radius_cm', .01, 100000))
    if kind == 'spot':
        outer = number(spec.get('outer_cone_degrees', 44), 'light.outer_cone_degrees', .01, 89)
        inner = number(spec.get('inner_cone_degrees', 0), 'light.inner_cone_degrees', 0, outer)
        light.set_outer_cone_angle(outer)
        light.set_inner_cone_angle(inner)
    if kind == 'rect':
        for key, setter, lower, upper in (
            ('source_width_cm', light.set_source_width, .01, 100000),
            ('source_height_cm', light.set_source_height, .01, 100000),
            ('barn_door_angle_degrees', light.set_barn_door_angle, 0, 90),
            ('barn_door_length_cm', light.set_barn_door_length, 0, 100000),
        ):
            if spec.get(key) is not None:
                setter(number(spec[key], 'light.' + key, lower, upper))
        texture = optional_asset(spec, 'source_texture', unreal.Texture)
        if texture is not None:
            light.set_source_texture(texture)
    return actor


def load_creator_environment(world, actors, name, lighting, background):
    if not isinstance(name, str) or name not in CREATOR_ENVIRONMENTS:
        raise ValueError('Unknown stock MetaHuman Creator lighting environment.')

    packages = [CREATOR_ENVIRONMENT_ROOT + asset for asset in ('L_BaseEnvironment', name)]
    streams = []
    for package in packages:
        stream = unreal.EditorLevelUtils.add_level_to_world(world, package, unreal.LevelStreamingDynamic)
        if LIVE and stream is not None:
            STATE.setdefault('stage_streams', []).append(stream)
        if stream is None or stream.get_loaded_level() is None or not stream.is_level_visible():
            raise RuntimeError(f'Could not load the local MetaHuman Creator level {package}.')
        streams.append(stream)

    base, environment = (stream.get_loaded_level() for stream in streams)
    level_actors = actors.get_all_level_actors()
    base_actors = [actor for actor in level_actors if actor.get_outer() == base]
    environment_actors = [actor for actor in level_actors if actor.get_outer() == environment]
    rig = next((actor for actor in environment_actors if actor.get_class().get_name() == 'LightMouseRotator_C'), None)
    dome = next((actor for actor in base_actors if actor.get_class().get_name() == 'BP_HalfSphereBackground_C'), None)
    volume = next((actor for actor in base_actors if isinstance(actor, unreal.PostProcessVolume)), None)
    if rig is None or rig.get_attach_parent_actor() is None or dome is None or volume is None:
        raise RuntimeError(f'The installed MetaHuman Creator level {name} lacks its light rig or base environment.')
    if not volume.get_editor_property('enabled') or not volume.get_editor_property('unbound'):
        raise RuntimeError('The MetaHuman Creator base post-process volume is inactive.')

    camera_yaw = number(lighting.get('camera_yaw_degrees', 0), 'lighting.camera_yaw_degrees', -180, 180)
    slider_yaw = number(lighting.get('yaw_degrees'), 'lighting.yaw_degrees', -270, 270)
    parent = rig.get_attach_parent_actor()
    rotation = parent.get_actor_rotation()
    parent_default_yaw = rotation.yaw
    rotation.yaw += camera_yaw
    parent.set_actor_rotation(rotation, False)
    STATE['creator_rig_parent'] = (parent, rotation.pitch, parent_default_yaw, rotation.roll, camera_yaw)
    rig.call_method('SetRotation', args=(slider_yaw,))
    if background is not None:
        dome.call_method('SetBackgroundColor', args=(linear_color(background, 'background_srgb'),))

    light_components = []
    for actor in environment_actors:
        for light in actor.get_components_by_class(unreal.LightComponentBase):
            if not light.is_visible():
                continue
            if isinstance(light, unreal.LightComponent):
                light.set_transmission(True)
            light_components.append((actor, light))
    if not light_components:
        raise RuntimeError(f'The MetaHuman Creator environment {name} contains no active lights.')
    if LIVE:
        STATE['creator_controls'] = rig, dome, light_components
    backdrop = next((actor for actor in environment_actors if actor.get_actor_label() == 'AirGlow'), None)
    REPORT['light_count'] = len(light_components)
    REPORT['creator_environment'] = dict(name=name, packages=packages, rig=rig.get_path_name(),
                                         rig_parent_yaw=parent.get_actor_rotation().yaw,
                                         rig_parent_default_yaw=parent_default_yaw, slider_yaw=slider_yaw,
                                         background=dome.get_path_name(), air_glow=backdrop.get_path_name() if backdrop else None,
                                         post_process_volume=volume.get_path_name(), lights=creator_light_rows(light_components))


def creator_light_rows(components):
    lights = []
    for actor, light in components:
        row = dict(actor=actor.get_actor_label(), asset=actor.get_path_name(), type=light.get_class().get_name())
        if isinstance(light, unreal.LightComponent):
            row['transmission'] = light.get_editor_property('transmission')
        location = light.get_world_location()
        row['position_cm'] = [location.x, location.y, location.z]
        lights.append(row)
    return lights


def apply_creator_epic_postprocess(camera, exposure):
    # UE 5.8 MetaHumanCharacterEditorRenderingQualitySettings.cpp applies these overrides after the base volume.
    properties = {
        'bloom_intensity': 0.0,
        'auto_exposure_method': unreal.AutoExposureMethod.AEM_MANUAL,
        'auto_exposure_bias': exposure,
        'auto_exposure_apply_physical_camera_exposure': False,
        'lens_flare_intensity': 0.0,
        'vignette_intensity': 0.0,
        'blue_correction': 0.0,
        'expand_gamut': 0.0,
        'tone_curve_amount': 1.0,
        'motion_blur_amount': 0.0,
        'motion_blur_max': 0.0,
        'path_tracing_max_bounces': 4,
    }
    settings = camera.get_editor_property('post_process_settings')
    for name, value in properties.items():
        settings.set_editor_property('override_' + name, True)
        settings.set_editor_property(name, value)
    camera.set_editor_property('post_process_settings', settings)
    camera.set_editor_property('post_process_blend_weight', 1.0)
    settings = camera.get_editor_property('post_process_settings')
    actual = {name: settings.get_editor_property(name) for name in properties}
    if abs(actual['auto_exposure_bias'] - exposure) > .00001 or any(
            not settings.get_editor_property('override_' + name) or
            (name != 'auto_exposure_bias' and actual[name] != value) for name, value in properties.items()):
        raise RuntimeError('Unreal did not apply the MetaHuman Creator Epic post-process settings.')
    actual['auto_exposure_method'] = str(actual['auto_exposure_method'])
    REPORT['creator_environment']['post_process'] = actual


def stage_material(name, rgb, lit):
    color_value = linear_color(rgb, 'background_srgb')
    if LIVE:
        cache = STATE.setdefault('stage_materials', {})
        if lit in cache:
            cache[lit].set_vector_parameter_value('StageColor', color_value)
            return cache[lit]
    material = unreal.new_object(unreal.Material, name=name)
    if not lit:
        material.set_editor_property('shading_model', unreal.MaterialShadingModel.MSM_UNLIT)
    editor = unreal.MaterialEditingLibrary
    color_type = unreal.MaterialExpressionVectorParameter if LIVE else unreal.MaterialExpressionConstant3Vector
    color = editor.create_material_expression(material, color_type, -200, 0)
    if LIVE:
        color.set_editor_property('parameter_name', 'StageColor')
        color.set_editor_property('default_value', color_value)
    else:
        color.set_editor_property('constant', color_value)
    color_property = unreal.MaterialProperty.MP_BASE_COLOR if lit else unreal.MaterialProperty.MP_EMISSIVE_COLOR
    if not editor.connect_material_property(color, '', color_property):
        raise RuntimeError(f'Could not build the {name} material.')
    if lit:
        roughness = editor.create_material_expression(material, unreal.MaterialExpressionConstant, -200, 160)
        roughness.set_editor_property('r', .92)
        if not editor.connect_material_property(roughness, '', unreal.MaterialProperty.MP_ROUGHNESS):
            raise RuntimeError('Could not set the floor material roughness.')
    errors = editor.recompile_material(material)
    if errors:
        raise RuntimeError(f'Could not compile {name}: ' + '; '.join(errors))
    if LIVE:
        instance = unreal.MaterialLibrary.create_dynamic_material_instance(STATE['world'], material)
        if instance is None:
            raise RuntimeError(f'Could not create the {name} material instance.')
        cache[lit] = instance
        return instance
    return material


def stage_cube(actors, name, position, rotation, scale, material):
    actor = actors.spawn_actor_from_class(unreal.StaticMeshActor, position, rotation, transient=True)
    if actor is None:
        raise RuntimeError(f'Could not create the {name}.')
    if LIVE:
        STATE.setdefault('stage_actors', []).append(actor)
    actor.set_actor_label(name)
    mesh = actor.get_component_by_class(unreal.StaticMeshComponent)
    mesh.set_static_mesh(unreal.load_asset('/Engine/BasicShapes/Cube.Cube'))
    mesh.set_material(0, material)
    actor.set_actor_scale3d(scale)
    return mesh


def add_floor(actors, body, camera_location, rgb):
    origin, extent, _ = unreal.SystemLibrary.get_component_bounds(body)
    ground = origin.z - extent.z - .15
    visible = camera_location.z > ground + 1
    if not visible:
        REPORT['warnings'].insert(0, '机位接近或低于脚底，已隐藏地面以免挡住人物。')
        if not LIVE:
            return
    floor = stage_material('HumanDuckLumenFloor', rgb, True)
    mesh = stage_cube(actors, 'HumanDuck Preview Floor', unreal.Vector(origin.x, origin.y, ground - 3),
                      unreal.Rotator(), unreal.Vector(20, 20, .06), floor)
    STATE['floor_material'] = floor
    if LIVE:
        STATE['camera_floor'] = (mesh, ground)
        mesh.set_visibility(visible)
    if visible:
        REPORT['floor_top_cm'] = ground


def backdrop_transform(location, target, rotation, horizontal_fov, vertical_fov, subject_extent):
    forward = unreal.MathLibrary.get_forward_vector(rotation)
    distance = max(600, (target - location).length() + 4 * subject_extent.length())
    width = distance * math.tan(math.radians(horizontal_fov) / 2) * .023
    height = distance * math.tan(math.radians(vertical_fov) / 2) * .023
    return location + forward * distance, unreal.Vector(.02, width, height)


def add_backdrop(actors, location, target, rotation, horizontal_fov, vertical_fov, rgb, subject_extent):
    # An unlit card follows the requested camera and stays outside the hardware lighting scene.
    material = stage_material('HumanDuckLumenBackdrop', rgb, False)
    position, scale = backdrop_transform(location, target, rotation, horizontal_fov, vertical_fov, subject_extent)
    mesh = stage_cube(actors, 'HumanDuck Preview Background', position, rotation, scale, material)
    if LIVE:
        mesh.set_mobility(unreal.ComponentMobility.MOVABLE)
    mesh.set_cast_shadow(False)
    mesh.set_visible_in_ray_tracing(False)
    mesh.set_affect_dynamic_indirect_lighting(False)
    mesh.set_affect_distance_field_lighting(False)
    STATE['background_material'] = material
    STATE['camera_backdrop'] = (mesh.get_owner(), subject_extent)


def report_stage(stage):
    lighting = stage['lighting']
    REPORT['warnings'] = STATE['camera_warnings'] + lighting['warnings']
    REPORT.update(lighting_preset=lighting.get('preset'), exposure_ev=stage['exposure_ev'])
    if LIVE:
        REPORT.update(background_srgb=stage['background_srgb'], lighting_yaw_degrees=lighting.get('yaw_degrees'))


def build_stage(stage, location, target, rotation, horizontal, vertical):
    report_stage(stage)
    lighting = stage['lighting']
    creator = lighting.get('creator_environment')
    background = stage['background_srgb']
    exposure = stage['exposure_ev']
    actors = STATE['actors']
    if creator is not None:
        if LIVE:
            if STATE.pop('local_exposure_applied', False):
                for name, value in STATE['local_exposure_defaults'].items():
                    command(f'{name} {value}')
            STATE['creator_quality_applied'] = True
        for value in CREATOR_STAGE_COMMANDS:
            command(value)
        load_creator_environment(STATE['world'], actors, creator, lighting, background)
        if 'camera_component' in STATE:
            apply_creator_epic_postprocess(STATE['camera_component'], exposure)
        return

    if LIVE:
        if STATE.pop('creator_quality_applied', False):
            command(f"sg.EffectsQuality {STATE['stage_effects_quality']}")
        for name in ('r.Lumen.ScreenProbeGather.ScreenTraces', 'r.Lumen.Reflections.ScreenTraces'):
            command(f'{name} {LUMEN_SWITCHES[name]}')
        if 'camera_component' in STATE:
            STATE['camera_component'].set_editor_property('post_process_blend_weight', 0.0)
        STATE['local_exposure_applied'] = True
    for name, value in LOCAL_EXPOSURE_CVARS.items():
        command(f'{name} {exposure:.7f}' if name == 'r.ExposureOffset' else f'{name} {value}')
    if abs(unreal.SystemLibrary.get_console_variable_float_value('r.ExposureOffset') - exposure) > .00001:
        raise RuntimeError('Unreal did not apply the requested exposure.')
    lights = [add_light(actors, light) for light in lighting['lights']]
    if LIVE and lighting.get('preset') == 'Studio':
        STATE['studio_lights'] = [(actor, actor.get_actor_location(), actor.get_actor_rotation()) for actor in lights]
    REPORT['light_count'] = len(lights)
    add_floor(actors, STATE['character_meshes']['Body'], location, stage['floor_srgb'] or [.45, .45, .45])
    if background is not None:
        _, extent = STATE['character'].get_actor_bounds(False)
        add_backdrop(actors, location, target, rotation, horizontal, vertical, background, extent)


class LoadedCharacter(NamedTuple):
    blueprint: str
    assembly_project: str | None
    asset: object
    actor_class: object
    wardrobe_source: object | None


def locate_cached_assembly(assembly_project, blueprint):
    if not isinstance(assembly_project, str) or not assembly_project:
        raise ValueError('The cached character requires its UE project path.')
    project = Path(assembly_project)
    host = project.parent
    host_id = ASSEMBLY_HOST.fullmatch(host.name)
    if (not project.is_absolute() or '..' in project.parts or project.suffix.lower() != '.uproject' or
            host.parent != ASSEMBLY_CACHE or host_id is None):
        raise ValueError('Expected a character project within this installation’s Lumen assembly cache.')
    prefix = 'HD_Lumen_' + host_id[1]
    assembled = prefix + '_Assembled'
    asset = 'BP_' + prefix
    root = f'/Game/HumanDuck/{assembled}/'
    if blueprint != root + asset + '.' + asset:
        raise ValueError('The cached character blueprint does not match its assembly namespace.')
    content = host / 'Content' / 'HumanDuck'
    directory = content / assembled
    marker_file = host / 'assembly-ready.json'
    source_file = content / (prefix + '.uasset')
    blueprint_file = directory / (asset + '.uasset')
    has_reparse = PROJECT_CONTENT['has_reparse']
    for item in (*project.parents, project, content.parent, content, directory, marker_file, source_file, blueprint_file):
        if has_reparse(item.lstat()):
            raise ValueError(f'The cached character contains a redirected path: {item}.')
    if not all(file.is_file() for file in (project, marker_file, source_file, blueprint_file)) or not directory.is_dir():
        raise ValueError('The cached character is missing its project or generated assets.')
    marker = PROJECT_CONTENT['read_json'](marker_file, 128 * 1024)
    key = marker.get('Key') if isinstance(marker, dict) else None
    if (not isinstance(key, str) or ASSEMBLY_KEY.fullmatch(key) is None or not key.startswith(host_id[1]) or
            marker.get('Project') != project.name or marker.get('Blueprint') != blueprint):
        raise ValueError('The cached character does not have a matching completed assembly.')
    if reparse := PROJECT_CONTENT['first_reparse'](directory):
        raise ValueError(f'The cached character contains a redirected asset: {reparse}.')
    return project, root, directory, content, f'/Game/HumanDuck/{prefix}.{prefix}'


def mount_cached_assembly(assembly_project, blueprint):
    project, root, directory, content, wardrobe_source = locate_cached_assembly(assembly_project, blueprint)
    if project.parent == Path(os.path.abspath(unreal.Paths.project_dir())):
        return None
    local = Path(os.path.abspath(unreal.Paths.project_content_dir())) / 'HumanDuck' / directory.name
    if local.exists():
        raise ValueError('The cached character namespace overlaps content in the running UE project.')
    mounted = STATE.setdefault('mounted_assemblies', {})
    if root not in mounted:
        command(f'PackageName.RegisterMountPoint {root} "{directory.as_posix()}/"')
        mounted[root] = project
    elif mounted[root] != project:
        raise ValueError('The cached character namespace is already mounted from another project.')
    return content, wardrobe_source


def load_cached_wardrobe_source(location):
    content, source_path = location
    path = f'"{content.as_posix()}/"'
    # The native wardrobe fitter looks up the original MetaHuman Character in /Game/HumanDuck.
    # Keep the object alive after removing the temporary parent mount so sibling packages stay independent.
    command(f'PackageName.RegisterMountPoint /Game/HumanDuck/ {path}')
    try:
        asset = unreal.load_asset(source_path, follow_redirectors=False)
        if not isinstance(asset, unreal.MetaHumanCharacter):
            raise RuntimeError('Could not load the original character for live wardrobe fitting.')
        return asset
    finally:
        command(f'PackageName.UnregisterMountPoint /Game/HumanDuck/ {path}')


def load_character_blueprint(blueprint, assembly_project=None):
    if not isinstance(blueprint, str) or not blueprint.startswith('/Game/HumanDuck/'):
        raise ValueError('Expected an assembled HumanDuck blueprint under /Game/HumanDuck/.')
    for loaded in (STATE.get('active_blueprint'), STATE.get('preloaded_character')):
        if loaded is not None and loaded.blueprint == blueprint and (assembly_project is None or loaded.assembly_project == assembly_project):
            return loaded
    location = None if assembly_project is None else mount_cached_assembly(assembly_project, blueprint)
    asset = unreal.load_asset(blueprint, follow_redirectors=False)
    if not isinstance(asset, unreal.Blueprint):
        raise RuntimeError(f'Could not load the assembled character blueprint {blueprint}.')
    actor_class = asset.generated_class()
    if actor_class is None:
        raise RuntimeError('The assembled character blueprint has no generated class.')
    source = None if location is None else load_cached_wardrobe_source(location)
    return LoadedCharacter(blueprint, assembly_project, asset, actor_class, source)


def spawn_character_blueprint(loaded, actors):
    actor = actors.spawn_actor_from_class(loaded.actor_class, unreal.Vector(0, 0, 0), transient=True)
    if actor is None:
        raise RuntimeError('Could not spawn the assembled character.')
    return actor


def get_character(request, levels, actors):
    if not LIVE and hasattr(unreal, 'HumanDuckOfflineAssemblyLibrary'):
        raise RuntimeError('The HumanDuckOffline receiver is loaded. Disable it before rendering.')
    blueprint = request.get('blueprint')
    if blueprint is not None:
        if unreal.EditorLoadingAndSavingUtils.new_blank_map(False) is None:
            raise RuntimeError('Could not open a temporary Unreal level.')
        loaded = load_character_blueprint(blueprint)
        candidates = [spawn_character_blueprint(loaded, actors)]
        if LIVE:
            STATE['active_blueprint'] = loaded
        REPORT['blueprint'] = blueprint
    else:
        level = request.get('level', DEFAULT_LEVEL)
        if not isinstance(level, str) or not level.startswith('/Game/HumanDuck/') or not levels.load_level(level):
            raise RuntimeError('Could not load the saved HumanDuck render level.')
        candidates = actors.get_all_level_actors()
        REPORT['level'] = level
    return find_bound_character(candidates)


def find_bound_character(candidates):
    characters = []
    for actor in candidates:
        meshes = {mesh.get_name(): mesh for mesh in actor.get_components_by_class(unreal.SkeletalMeshComponent)}
        if {'Body', 'Face'} <= meshes.keys():
            characters.append((actor, meshes))
    if len(characters) != 1:
        raise RuntimeError(f'Expected one assembled face and body in the scene. Found {len(characters)}.')
    actor, meshes = characters[0]
    if not all(meshes[name].get_editor_property('skeletal_mesh_asset') is not None and
               meshes[name].get_num_bones() > 100 for name in ('Body', 'Face')):
        raise RuntimeError('The character is missing a bound head or body mesh.')
    return actor, meshes


def report_character(actor, meshes):
    REPORT['components'] = sorted(meshes)
    REPORT['actor'] = actor.get_path_name()


def configure_character_lod(character, meshes, requested):
    if requested is None:
        return {}
    if type(requested) is not int or requested != 0:
        raise ValueError('The Lumen character still uses LOD 0.')
    sync = character.get_component_by_class(unreal.LODSyncComponent)
    if sync is None or sync.get_editor_property('min_lod') > requested:
        raise RuntimeError('The assembled character does not have the complete head and body detail levels.')
    # Update the spawned instance without triggering Blueprint construction or changing the asset.
    sync.set_editor_property('forced_lod', requested, unreal.PropertyAccessChangeNotifyMode.NEVER)
    for name in ('Face', 'Body'):
        meshes[name].set_forced_lod(requested + 1)
    return dict(lod_sync=sync, requested_lod=requested, expected_lods={name: requested for name in ('Face', 'Body')})


def character_lods():
    return {name: mesh.get_predicted_lod_level() for name, mesh in STATE['character_meshes'].items()}


def skin_materials(lods, all_texture_slots=False):
    editor = unreal.get_editor_subsystem(unreal.SkeletalMeshEditorSubsystem)
    if editor is None:
        return {}
    editing = unreal.MaterialEditingLibrary
    result = {}
    for name, component in STATE['character_meshes'].items():
        mesh = component.get_editor_property('skeletal_mesh_asset')
        lod = lods[name]
        slots = component.get_material_slot_names()
        for section in range(editor.get_num_sections(mesh, lod)):
            index = editor.get_lod_material_slot(mesh, lod, section)
            if not 0 <= index < len(slots):
                continue
            slot = str(slots[index])
            if not any(part in slot.lower() for part in ('head', 'body', 'combined')):
                continue
            material = component.get_material(index)
            if material is None:
                continue
            if not isinstance(material, (unreal.MaterialInstance, unreal.Material)):
                continue
            parameters = ['Basecolor', 'Normal', 'Cavity']
            if all_texture_slots:
                parameters.append('Roughness')
                if name == 'Face':
                    parameters.extend(f'Basecolor Animated Delta cm{i}' for i in range(1, 4))
                    parameters.extend(f'Normal Animated Delta wm{i}' for i in range(1, 4))
            result[name] = read_skin_material(editing, slot, material, parameters)
            break
    return result


def read_skin_material(editing, slot, material, parameters=('Basecolor', 'Normal', 'Cavity')):
    textures = {}
    parent = material.get_editor_property('parent') if isinstance(material, unreal.MaterialInstance) else None
    for parameter in parameters:
        if isinstance(material, unreal.MaterialInstanceDynamic):
            texture = material.get_texture_parameter_value(parameter)
        elif isinstance(material, unreal.MaterialInstanceConstant):
            texture = editing.get_material_instance_texture_parameter_value(material, parameter)
        elif isinstance(material, unreal.Material):
            texture = editing.get_material_default_texture_parameter_value(material, parameter)
        else:
            texture = None
        textures[parameter] = texture.get_path_name() if texture is not None else None
    return dict(slot=slot, material=material.get_path_name(),
                parent=parent.get_path_name() if parent is not None else None, textures=textures)


def face_materials():
    component = STATE['character_meshes']['Face']
    names = {'eyeLeft_shader_shader', 'eyeRight_shader_shader', 'eyeshell_shader_shader', 'eyeEdge_shader_shader',
             'eyelashes_shader_shader', 'eyelashes_HiLOD_shader_shader', 'teeth_shader_shader'}
    result = {}
    for index, slot_name in enumerate(component.get_material_slot_names()):
        slot = str(slot_name)
        if slot not in names:
            continue
        material = component.get_material(index)
        if material is None:
            continue
        chain = []
        while material is not None and len(chain) < 16:
            chain.append(material.get_path_name())
            material = material.get_editor_property('parent') if isinstance(material, unreal.MaterialInstance) else None
        result[slot] = chain
    return result


def spawn_preview_camera(actors, location, rotation, horizontal_fov, aspect_ratio):
    camera = actors.spawn_actor_from_class(unreal.CameraActor, location, rotation, transient=True)
    if camera is None:
        raise RuntimeError('Could not create the HumanDuck preview camera.')
    camera.set_actor_label('HumanDuck Preview Camera')
    component = camera.get_component_by_class(unreal.CameraComponent)
    component.set_field_of_view(horizontal_fov)
    component.set_aspect_ratio(aspect_ratio)
    component.set_constraint_aspect_ratio(True)
    return camera, component


def setup():
    request = json.loads(REQUEST.read_text(encoding='utf-8-sig'))
    if not isinstance(request, dict) or type(request.get('schema_version')) is not int or request['schema_version'] != 1:
        raise ValueError('Unsupported Lumen render request version.')
    size = request.get('resolution')
    view = request.get('camera')
    if not isinstance(size, dict) or not isinstance(view, dict):
        raise ValueError('The render request requires resolution and camera objects.')
    width, height = size.get('width'), size.get('height')
    max_size = 1280 if LIVE else 1920
    if any(type(value) is not int or not 16 <= value <= max_size for value in (width, height)):
        raise ValueError(f'Render width and height must be integers from 16 to {max_size} pixels.')
    if LIVE and not hasattr(unreal, 'HumanDuckLumenViewportLibrary'):
        raise RuntimeError('The HumanDuck receiver with live viewport support is not loaded.')
    stage = read_stage(request, request.get('blueprint') is not None)
    location, target, rotation, horizontal, vertical, near, mirror = parse_camera(view, (width, height))
    camera_warnings = []
    if view.get('far_clip_cm') is not None:
        camera_warnings.append('Unreal perspective uses an infinite far clip plane.')
    if near is not None and near < 1:
        camera_warnings.append('Unreal clamps the preview near clip plane to 1 cm.')
    STATE['camera_warnings'] = camera_warnings

    levels = unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)
    actors = unreal.get_editor_subsystem(unreal.EditorActorSubsystem)
    editor = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem)
    project_content = PROJECT_CONTENT['mount_preview_project']()
    if project_content is not None:
        STATE['preview_project_content'] = project_content
        REPORT['preview_content_mounts'] = sorted(project_content.mounted)
    character, meshes = get_character(request, levels, actors)
    report_character(character, meshes)
    STATE['character'] = character
    STATE['character_meshes'] = {name: meshes[name] for name in ('Face', 'Body')}
    if LIVE and hasattr(unreal, 'HumanDuckLumenWardrobeLibrary'):
        REPORT['wardrobe_slots'] = list(unreal.HumanDuckLumenWardrobeLibrary.active_wardrobe_slots(character))
    if LIVE and request.get('live_appearance') is not None:
        apply_live_appearance(request['live_appearance'])
    STATE.update(configure_character_lod(character, meshes, request.get('character_lod')))
    STATE['world'] = editor.get_editor_world()
    STATE['levels'] = levels
    STATE['actors'] = actors
    levels.editor_set_game_view(True)
    for name, value in LUMEN_SWITCHES.items():
        command(f'{name} {value}')
    for value in ('viewmode lit', 'ShowFlag.GlobalIllumination 1', 'ShowFlag.LumenGlobalIllumination 1',
                  'ShowFlag.LumenReflections 1', 'r.MotionBlurQuality 0', 'r.ScreenPercentage 100', 'r.AntiAliasingMethod 2'):
        command(value)
    if LIVE:
        # Adding a Creator sublevel makes it current in the editor. Keep the camera in the persistent level.
        camera, component = spawn_preview_camera(actors, location, rotation, horizontal, width / height)
        STATE.update(camera=camera, camera_component=component)
        STATE['local_exposure_defaults'] = {
            name: (unreal.SystemLibrary.get_console_variable_int_value(name) if type(value) is int else
                   unreal.SystemLibrary.get_console_variable_float_value(name))
            for name, value in LOCAL_EXPOSURE_CVARS.items()
        }
        STATE['stage_effects_quality'] = unreal.SystemLibrary.get_console_variable_int_value('sg.EffectsQuality')
        STATE['stage'] = stage
    build_stage(stage, location, target, rotation, horizontal, vertical)
    if LIVE:
        REPORT['stage_actor_count'] = len(STATE.get('stage_actors', []))
        REPORT['stage_stream_count'] = len(STATE.get('stage_streams', []))
    if near is not None:
        command(f'r.SetNearClipPlane {near:.7f}')
    capture_settings()
    if not LIVE:
        camera, component = spawn_preview_camera(actors, location, rotation, horizontal, width / height)
        if stage['lighting'].get('creator_environment') is not None:
            apply_creator_epic_postprocess(component, stage['exposure_ev'])
    editor.set_level_viewport_camera_info(location, rotation)
    unreal.AutomationLibrary.finish_loading_before_screenshot()
    warmup = time.monotonic()
    STATE.update(camera=camera, camera_component=component, size=(width, height), phase='warmup', next=warmup + 5,
                 lod_deadline=warmup + 25, initial_camera_yaw=rotation.yaw, near=near)
    REPORT.update(camera=request['camera'], horizontal_fov_degrees=horizontal, mirror_horizontally=mirror)


def write_report(name, value):
    path = OUTPUT / name
    temporary = path.with_suffix(path.suffix + '.tmp')
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False), encoding='utf-8')
    temporary.replace(path)


def write_live_status(state):
    write_report('live-status.json', dict(REPORT, state=state, pid=os.getpid(), success=state in ('ready', 'stopped'),
                                         renderer='lumen-hardware-raytracing', rhi='D3D12 SM6'))


def read_character_diagnostics():
    lods = character_lods()
    REPORT['character_lods'] = lods
    if 'expected_lods' in STATE and (lods != STATE['expected_lods'] or
            STATE['lod_sync'].get_editor_property('forced_lod') != STATE['requested_lod']):
        raise RuntimeError(f'Unreal changed the character LODs during capture: {lods}.')
    try:
        REPORT['skin_materials'] = skin_materials(lods)
    except (AttributeError, RuntimeError, TypeError) as error:
        unreal.log_warning(f'Could not read the skin material diagnostics: {error}')
    REPORT['face_materials'] = face_materials()
    capture_settings()


def move_live_camera(view):
    location, target, rotation, horizontal, vertical, near, mirror = parse_camera(view, STATE['size'])
    STATE['camera'].set_actor_location_and_rotation(location, rotation, False, True)
    STATE['camera_component'].set_field_of_view(horizontal)
    if near is not None and near != STATE['near']:
        command(f'r.SetNearClipPlane {near:.7f}')
        STATE['near'] = near
    update_stage_camera(location, target, rotation, horizontal, vertical)
    REPORT.update(camera=view, mirror_horizontally=mirror, horizontal_fov_degrees=horizontal)


def update_stage_camera(location, target, rotation, horizontal, vertical):
    yaw_delta = math.remainder(rotation.yaw - STATE['initial_camera_yaw'], 360)
    if 'creator_rig_parent' in STATE:
        parent, pitch, default_yaw, roll, original_camera_yaw = STATE['creator_rig_parent']
        parent.set_actor_rotation(unreal.Rotator(pitch=pitch, yaw=default_yaw + original_camera_yaw + yaw_delta, roll=roll), False)
        REPORT['creator_environment']['rig_parent_yaw'] = parent.get_actor_rotation().yaw
    elif 'studio_lights' in STATE:
        angle = math.radians(yaw_delta)
        cosine, sine = math.cos(angle), math.sin(angle)
        for actor, initial_position, initial_rotation in STATE['studio_lights']:
            x, y, z = initial_position.x, initial_position.y, initial_position.z
            actor.set_actor_location_and_rotation(unreal.Vector(x * cosine - y * sine, x * sine + y * cosine, z),
                                                  unreal.Rotator(pitch=initial_rotation.pitch, yaw=initial_rotation.yaw + yaw_delta,
                                                                 roll=initial_rotation.roll), False, True)
    if 'camera_backdrop' in STATE:
        backdrop, extent = STATE['camera_backdrop']
        position, scale = backdrop_transform(location, target, rotation, horizontal, vertical, extent)
        backdrop.set_actor_location_and_rotation(position, rotation, False, True)
        backdrop.set_actor_scale3d(scale)
    if 'camera_floor' in STATE:
        mesh, ground = STATE['camera_floor']
        visible = location.z > ground + 1
        if mesh.is_visible() != visible:
            mesh.set_visibility(visible)
        if visible:
            REPORT['floor_top_cm'] = ground
        else:
            REPORT.pop('floor_top_cm', None)


def clear_live_stage():
    for key in ('creator_controls', 'creator_rig_parent', 'studio_lights', 'camera_backdrop',
                'camera_floor', 'background_material', 'floor_material'):
        STATE.pop(key, None)
    REPORT.pop('creator_environment', None)
    REPORT.pop('floor_top_cm', None)
    actors = STATE['actors']
    stage_actors = STATE.get('stage_actors', [])
    while stage_actors:
        if not actors.destroy_actor(stage_actors[-1]):
            raise RuntimeError('Could not remove the previous live lighting actor.')
        stage_actors.pop()
    streams = STATE.get('stage_streams', [])
    while streams:
        stream = streams[-1]
        level = stream.get_loaded_level()
        if level is None:
            stream.set_is_requesting_unload_and_removal(True)
        elif not unreal.EditorLevelUtils.remove_level_from_world(level, False, False):
            raise RuntimeError('Could not remove the previous MetaHuman Creator lighting level.')
        streams.pop()


def update_creator_stage(stage):
    report_stage(stage)
    lighting = stage['lighting']
    rig, dome, _ = STATE['creator_controls']
    parent, pitch, default_yaw, roll, _ = STATE['creator_rig_parent']
    STATE['creator_rig_parent'] = parent, pitch, default_yaw, roll, lighting.get('camera_yaw_degrees', 0)
    rig.call_method('SetRotation', args=(lighting['yaw_degrees'],))
    if stage['background_srgb'] is not None:
        dome.call_method('SetBackgroundColor', args=(linear_color(stage['background_srgb'], 'background_srgb'),))
    REPORT['creator_environment']['slider_yaw'] = lighting['yaw_degrees']
    apply_creator_epic_postprocess(STATE['camera_component'], stage['exposure_ev'])


def stage_error(sequence, error):
    if sequence == REPORT.get('last_stage_error', {}).get('sequence'):
        return
    result = dict(schema_version=1, sequence=sequence, error=str(error))
    REPORT['last_stage_error'] = result
    write_report(f'live-stage-error-{sequence}.json', result)


def apply_live_stage(stage, sequence):
    try:
        stage = read_stage(stage, 'blueprint' in REPORT)
    except (TypeError, ValueError) as error:
        stage_error(sequence, error)
        return
    previous = STATE['stage']
    if stage == previous:
        STATE.pop('rejected_stage', None)
        return
    if 'rejected_stage' in STATE and stage == STATE['rejected_stage'][0]:
        stage_error(sequence, STATE['rejected_stage'][1])
        return

    restore_live_sculpt_display()
    placement = parse_camera(REPORT['camera'], STATE['size'])[:5]
    creator = stage['lighting'].get('creator_environment')
    same_creator = creator is not None and creator == previous['lighting'].get('creator_environment')
    reset_background = previous['background_srgb'] is not None and stage['background_srgb'] is None
    try:
        if same_creator and not reset_background:
            update_creator_stage(stage)
        else:
            clear_live_stage()
            build_stage(stage, *placement)
            unreal.AutomationLibrary.finish_loading_before_screenshot()
        update_stage_camera(*placement)
        capture_settings()
    except Exception as error:
        # Keep the viewport usable if a local Creator asset or a stage specification fails.
        clear_live_stage()
        build_stage(previous, *placement)
        unreal.AutomationLibrary.finish_loading_before_screenshot()
        update_stage_camera(*placement)
        capture_settings()
        STATE['rejected_stage'] = (stage, str(error))
        stage_error(sequence, error)
    else:
        STATE['stage'] = stage
        STATE.pop('rejected_stage', None)
        REPORT['last_stage_sequence'] = sequence
        REPORT['stage_changes'] = REPORT.get('stage_changes', 0) + 1
        REPORT['stage_actor_count'] = len(STATE.get('stage_actors', []))
        REPORT['stage_stream_count'] = len(STATE.get('stage_streams', []))
    if 'creator_controls' in STATE:
        REPORT['creator_environment']['lights'] = creator_light_rows(STATE['creator_controls'][2])
    STATE['stage_frame_after'] = time.monotonic() + .3
    STATE['converge_until'] = STATE['stage_frame_after']


def adjust_stage_to_character():
    if 'camera_floor' in STATE:
        mesh, _ = STATE['camera_floor']
        origin, extent, _ = unreal.SystemLibrary.get_component_bounds(STATE['character_meshes']['Body'])
        ground = origin.z - extent.z - .15
        mesh.get_owner().set_actor_location(unreal.Vector(origin.x, origin.y, ground - 3), False, True)
        STATE['camera_floor'] = (mesh, ground)
    if 'camera_backdrop' in STATE:
        backdrop, _ = STATE['camera_backdrop']
        _, extent = STATE['character'].get_actor_bounds(False)
        STATE['camera_backdrop'] = (backdrop, extent)
    update_stage_camera(*parse_camera(REPORT['camera'], STATE['size'])[:5])


def apply_character_shape(path, revision):
    error = unreal.HumanDuckLumenShapeLibrary.apply_shape(STATE['character'], str(path), revision)
    if error:
        raise RuntimeError(error)


def retire_live_character(actors):
    shape_revision = REPORT.get('last_shape_revision', 0)
    if shape_revision:
        # Live shape deforms the shared skeletal mesh in memory. Restore its base before reusing the blueprint.
        reset = OUTPUT / 'live-reset-shape.bin'
        reset.write_bytes(struct.pack('<IIqII', 0x48534448, 1, 0, 0, 0))
        apply_character_shape(reset, 0)
    if not actors.destroy_actor(STATE['character']):
        if shape_revision:
            apply_character_shape(OUTPUT / f'live-shape-{shape_revision}.bin', shape_revision)
        raise RuntimeError('Could not retire the previous live character.')


def apply_live_character(request):
    if not isinstance(request, dict):
        raise ValueError('The live character request must be an object.')
    revision = request.get('revision')
    if type(revision) is not int or not 0 < revision <= 0x7fffffffffffffff:
        raise ValueError('The live character revision must be a positive integer.')
    if revision <= STATE.get('last_character_request', 0):
        return revision == REPORT.get('character_revision', 0)

    restore_live_sculpt_display()
    STATE['last_character_request'] = revision
    blueprint = request.get('blueprint')
    assembly_project = request.get('assembly_project')
    appearance = request.get('live_appearance')
    ack = dict(schema_version=1, revision=revision, pid=os.getpid(), requested_blueprint=blueprint,
               success=False, error=None)
    STATE['pending_character_ack'] = ack
    actors = STATE['actors']
    candidate = None
    try:
        # Lighting levels may be current. Both the camera and each character must outlive stage changes.
        persistent = STATE['camera'].get_outer()
        level_name = persistent.get_outermost().get_name().rsplit('/', 1)[-1]
        if STATE['levels'].get_current_level() != persistent and not STATE['levels'].set_current_level_by_name(level_name):
            raise RuntimeError('Could not make the persistent Lumen level current.')
        loaded = load_character_blueprint(blueprint, assembly_project)
        candidate = spawn_character_blueprint(loaded, actors)
        if candidate.get_outer() != persistent:
            raise RuntimeError('The new live character was spawned outside the persistent level.')
        _, meshes = find_bound_character([candidate])
        lod = configure_character_lod(candidate, meshes, 0)
        if appearance is not None:
            set_character_appearance(candidate, appearance)
        retire_live_character(actors)
    except Exception as error:
        if candidate is not None:
            actors.destroy_actor(candidate)
        ack['error'] = str(error)
        return False

    STATE.update(character=candidate, character_meshes={name: meshes[name] for name in ('Face', 'Body')}, **lod)
    previous = STATE.get('active_blueprint')
    if previous is not None and previous.blueprint != loaded.blueprint:
        STATE['preloaded_character'] = previous
    elif STATE.get('preloaded_character') is loaded:
        STATE.pop('preloaded_character')
    STATE['active_blueprint'] = loaded
    STATE['live_appearance'] = appearance
    STATE.pop('live_pose', None)
    STATE.pop('rejected_wardrobe_edit', None)
    REPORT.pop('level', None)
    REPORT.pop('last_wardrobe_error', None)
    REPORT.update(blueprint=blueprint, character_revision=revision, last_edit_revision=0, last_shape_revision=0,
                  last_texture_revision=0, last_wardrobe_revision=0)
    report_character(candidate, meshes)
    if hasattr(unreal, 'HumanDuckLumenWardrobeLibrary'):
        REPORT['wardrobe_slots'] = list(unreal.HumanDuckLumenWardrobeLibrary.active_wardrobe_slots(candidate))
    adjust_stage_to_character()
    now = time.monotonic()
    STATE['character_frame_after'] = now + .25
    STATE['character_lod_deadline'] = now + 5
    STATE['converge_until'] = STATE['character_frame_after']
    ack['success'] = True
    return True


def preload_live_character(request, sequence):
    if not isinstance(request, dict):
        raise ValueError('The preload character request must be an object.')
    revision = request.get('revision')
    if type(revision) is not int or not 0 < revision <= 0x7fffffffffffffff:
        raise ValueError('The preload character revision must be a positive integer.')
    if revision <= STATE.get('last_preload_request', 0):
        return
    STATE['last_preload_request'] = revision
    started = time.monotonic()
    blueprint = request.get('blueprint')
    project = request.get('assembly_project')
    error = None
    try:
        loaded = load_character_blueprint(blueprint, project)
        active = STATE.get('active_blueprint')
        if active is None or loaded.blueprint != active.blueprint:
            STATE['preloaded_character'] = loaded
    except Exception as failure:
        error = str(failure)
    write_report(f'live-preload-{revision}.json', dict(schema_version=1, revision=revision, sequence=sequence,
        pid=os.getpid(), blueprint=blueprint, assembly_project=project, success=error is None,
        elapsed_milliseconds=round((time.monotonic() - started) * 1000), error=error))


def write_live_frame(sequence):
    temporary = OUTPUT / 'live-frame.bin.tmp'
    width, height = STATE['size']
    if display := STATE.get('sculpt_display'):
        size = display['display'].get('resolution')
        if size:
            w, h = size['width'], size['height']
            if type(w) is not int or type(h) is not int or not (16 <= w <= width and 16 <= h <= height):
                raise ValueError('Invalid sculpt viewport resolution.')
            width, height = w, h
    error = unreal.HumanDuckLumenViewportLibrary.write_viewport_frame(STATE['camera'], width, height, sequence,
                                                                      REPORT['mirror_horizontally'], str(temporary))
    if error:
        raise RuntimeError(error)
    STATE['pending_frame'] = sequence


def publish_live_frame():
    try:
        (OUTPUT / 'live-frame.bin.tmp').replace(OUTPUT / 'live-frame.bin')
    except PermissionError:
        return
    sequence = STATE.pop('pending_frame')
    REPORT['last_sequence'] = sequence
    REPORT['frames'] = REPORT.get('frames', 0) + 1
    if sequence == 0:
        read_character_diagnostics()
        REPORT['width'], REPORT['height'] = STATE['size']
        write_live_status('ready')
    if ack := STATE.pop('pending_character_ack', None):
        if ack['success']:
            read_character_diagnostics()
        ack.update(sequence=sequence, blueprint=REPORT.get('blueprint'), actor=REPORT.get('actor'),
                   character_lods=REPORT.get('character_lods'), edit_revision=REPORT.get('last_edit_revision', 0))
        write_report(f"live-character-{ack['revision']}.json", ack)


def restore_live_sculpt_display():
    previous = STATE.pop('sculpt_display', None)
    if previous is None:
        return
    for component, index, material in previous['materials']:
        component.set_material(index, material)
    for component, index, section, lod in previous['sections']:
        component.show_material_section(index, section, True, lod)
    for component, ticked in previous['hidden']:
        component.set_visibility(True, False)
        if ticked:
            component.set_component_tick_enabled(True)
    for name, value in previous['flags'].items():
        command(f'{name} {value}')


def apply_live_sculpt_display(display):
    previous = STATE.get('sculpt_display')
    if display == (previous['display'] if previous else None):
        return
    restore_live_sculpt_display()
    if display is None:
        if previous:
            write_report('live-sculpt-display.json', dict(mode='result'))
        return
    mode = display['mode']
    if mode not in ('clay', 'base'):
        raise ValueError('Unknown sculpt display mode.')
    state = dict(display=display, materials=[], sections=[], hidden=[], flags={})
    STATE['sculpt_display'] = state
    flags = {'r.Lumen.DiffuseIndirect.Allow': 0, 'r.Lumen.Reflections.Allow': 0,
             'ShowFlag.DepthOfField': 0, 'ShowFlag.DynamicShadows': 0, 'ShowFlag.SubsurfaceScattering': 0}
    if mode == 'base':
        flags['ShowFlag.Lighting'] = 0
    for name, value in flags.items():
        state['flags'][name] = unreal.SystemLibrary.get_console_variable_int_value(name)
        command(f'{name} {value}')
    clay = None
    if mode == 'clay':
        clay = STATE.get('sculpt_clay_material')
        if clay is None:
            material = unreal.load_asset('/Engine/BasicShapes/BasicShapeMaterial.BasicShapeMaterial')
            clay = unreal.MaterialLibrary.create_dynamic_material_instance(STATE['world'], material)
            clay.set_vector_parameter_value('Color', unreal.LinearColor(.36, .36, .36, 1))
            STATE['sculpt_clay_material'] = clay
    for component in STATE['character'].get_components_by_class(unreal.PrimitiveComponent):
        name = component.get_name().lower()
        if 'brow' in name or 'lash' in name:
            visible = display['brows']
        elif 'hair' in name or 'wardrobenativegroom' in name:
            visible = display['hair']
        elif any(part in name for part in ('beard', 'fuzz', 'mustache', 'wardrobetop', 'wardrobebottom',
                                          'wardrobeshoes', 'wardrobenativeoutfit', 'wardrobenativecloth')):
            visible = mode != 'clay'
        elif isinstance(component, unreal.GroomComponent):
            asset = component.get_editor_property('groom_asset')
            groom = asset.get_name().lower() if asset else name
            visible = display['brows'] if 'brow' in groom or 'lash' in groom else display['hair']
        else:
            continue
        if not visible and component.is_visible():
            ticked = component.is_component_tick_enabled()
            state['hidden'].append((component, ticked))
            component.set_visibility(False, False)
            if ticked:
                component.set_component_tick_enabled(False)
    for key, component in STATE['character_meshes'].items():
        slots = [str(slot).lower() for slot in component.get_material_slot_names()]
        if clay:
            for index, slot in enumerate(slots):
                if any(part in slot for part in ('head', 'body', 'combined')):
                    state['materials'].append((component, index, component.get_material(index)))
                    component.set_material(index, clay)
        if key == 'Face' and not display['brows']:
            editor = unreal.get_editor_subsystem(unreal.SkeletalMeshEditorSubsystem)
            mesh = component.get_editor_property('skeletal_mesh_asset')
            lod = STATE['expected_lods'][key]
            for section in range(editor.get_num_sections(mesh, lod)):
                index = editor.get_lod_material_slot(mesh, lod, section)
                if 0 <= index < len(slots) and 'lash' in slots[index] and component.is_material_section_shown(index, lod):
                    state['sections'].append((component, index, section, lod))
                    component.show_material_section(index, section, False, lod)
    write_report('live-sculpt-display.json', dict(**display, hidden=[c.get_name() for c, _ in state['hidden']],
                 material_slots=len(state['materials']), lash_sections=len(state['sections'])))


def tick_live():
    if 'pending_frame' in STATE:
        publish_live_frame()
        return
    try:
        with (OUTPUT / 'live-command.json').open(encoding='utf-8-sig') as stream:
            data = stream.read(65537)
    except (FileNotFoundError, PermissionError):
        return
    if len(data) > 65536:
        raise ValueError('The live viewport request is too large.')
    request = json.loads(data)
    if not isinstance(request, dict) or type(request.get('schema_version')) is not int or request['schema_version'] != 1:
        raise ValueError('Unsupported live camera request version.')
    sequence = request.get('sequence')
    if type(sequence) is not int or not 0 < sequence <= 0x7fffffffffffffff:
        raise ValueError('The live camera sequence must be a positive integer.')
    if sequence <= REPORT['last_sequence']:
        return
    revision = request.get('edit_revision', 0)
    if type(revision) is not int or not 0 <= revision <= 0x7fffffffffffffff:
        raise ValueError('Invalid live character revision.')
    can_edit = request.get('character') is None or apply_live_character(request['character'])
    if can_edit and revision > max(REPORT.get('last_edit_revision', 0), STATE.get('rejected_wardrobe_edit', 0)):
        apply_live_edit(revision)
    camera = request.get('camera')
    if camera != REPORT['camera']:
        move_live_camera(camera)
        STATE['converge_until'] = time.monotonic() + .25
    if request.get('stage') is not None:
        apply_live_stage(request['stage'], sequence)
    apply_live_sculpt_display(request.get('sculpt_display'))
    now = time.monotonic()
    if now < max(STATE.get('stage_frame_after', 0), STATE.get('character_frame_after', 0)):
        return
    if 'character_lod_deadline' in STATE:
        if character_lods() != STATE['expected_lods'] and now < STATE['character_lod_deadline']:
            return
        STATE.pop('character_lod_deadline')
    write_live_frame(sequence)
    publish_live_frame()
    if request.get('preload_character') is not None:
        preload_live_character(request['preload_character'], sequence)


def apply_live_appearance(appearance, force=False):
    if isinstance(appearance, dict) and not force and appearance == STATE.get('live_appearance'):
        return
    set_character_appearance(STATE['character'], appearance)
    STATE['live_appearance'] = appearance


def set_character_appearance(character, appearance):
    if not isinstance(appearance, dict):
        raise ValueError('Invalid live character appearance.')
    error = unreal.HumanDuckLumenAppearanceLibrary.apply_appearance(
        character, json.dumps(appearance, separators=(',', ':')))
    if error:
        raise RuntimeError(error)


def prepare_live_textures(edit, edit_revision):
    previous = REPORT.get('last_texture_revision', 0)
    revision = edit.get('texture_revision', previous)
    if type(revision) is not int or not previous <= revision <= edit_revision:
        raise ValueError('Invalid live texture revision.')
    if revision == previous:
        return None
    manifest = OUTPUT / f'live-textures-{revision}' / 'manifest.json'
    error = unreal.HumanDuckLumenAppearanceLibrary.prepare_textures(STATE['character'], str(manifest), revision)
    if error:
        raise RuntimeError(error)
    return revision


def apply_live_edit(revision):
    path = OUTPUT / f'live-edit-{revision}.json'
    with path.open(encoding='utf-8') as stream:
        data = stream.read(2 * 1024 * 1024 + 1)
    if len(data) > 2 * 1024 * 1024:
        raise ValueError('The live character state exceeds the pose budget.')
    edit = json.loads(data)
    if not isinstance(edit, dict) or edit.get('schema_version') != 1 or edit.get('revision') != revision:
        raise ValueError('The live character state does not match its revision.')
    shape = edit.get('shape_revision')
    if type(shape) is not int or not 0 <= shape <= revision:
        raise ValueError('Invalid live DNA geometry revision.')
    wardrobe = edit.get('wardrobe_revision', 0)
    if type(wardrobe) is not int or not 0 <= wardrobe <= revision:
        raise ValueError('Invalid live wardrobe revision.')
    pose = edit.get('pose')
    if not isinstance(pose, dict):
        raise ValueError('Invalid live character pose.')
    appearance_changed = (wardrobe != REPORT.get('last_wardrobe_revision', 0) or
                          edit.get('texture_revision', 0) != REPORT.get('last_texture_revision', 0) or
                          (edit.get('appearance') is not None and edit['appearance'] != STATE.get('live_appearance')))
    update_pose = appearance_changed or pose != STATE.get('live_pose')
    # Animated material parameters belong to the original skin even while clay is displayed.
    if update_pose:
        restore_live_sculpt_display()
    if wardrobe != REPORT.get('last_wardrobe_revision', 0):
        library = unreal.HumanDuckLumenWardrobeLibrary
        wardrobe_path = OUTPUT / f'live-wardrobe-{wardrobe}.json'
        project_content = STATE.get('preview_project_content')
        error = None
        if wardrobe and project_content is not None:
            try:
                project_content.validate_wardrobe_file(wardrobe_path)
            except (OSError, ValueError) as exc:
                error = str(exc)
        if error is None:
            error = library.apply_wardrobe(STATE['character'], REPORT.get('blueprint', ''), str(wardrobe_path), wardrobe)
        if error:
            STATE['rejected_wardrobe_edit'] = revision
            REPORT['last_wardrobe_error'] = {'schema_version': 1, 'edit_revision': revision,
                                             'wardrobe_revision': wardrobe, 'error': error}
            write_report(f'live-edit-error-{revision}.json', REPORT['last_wardrobe_error'])
            unreal.log_warning(error)
            return
        REPORT['last_wardrobe_revision'] = wardrobe
        REPORT['wardrobe_slots'] = list(library.active_wardrobe_slots(STATE['character']))
        write_report(f'live-wardrobe-state-{wardrobe}.json',
                     dict(revision=wardrobe, slots=REPORT['wardrobe_slots']))
    if shape > REPORT.get('last_shape_revision', 0):
        apply_character_shape(OUTPUT / f'live-shape-{shape}.bin', shape)
        REPORT['last_shape_revision'] = shape
    texture_revision = prepare_live_textures(edit, revision)
    appearance = edit.get('appearance')
    if appearance is not None or texture_revision is not None:
        apply_live_appearance(appearance, force=texture_revision is not None)
    if update_pose:
        error = unreal.HumanDuckLumenPoseLibrary.apply_pose(STATE['character'], json.dumps(pose, separators=(',', ':')))
        if error:
            raise RuntimeError(error)
        STATE['live_pose'] = pose
    if texture_revision is not None:
        REPORT['last_texture_revision'] = texture_revision
        try:
            current_materials = skin_materials(character_lods(), all_texture_slots=True)
            write_report(f'live-texture-state-{texture_revision}.json',
                         dict(revision=texture_revision, skin_materials=current_materials))
        except (AttributeError, RuntimeError, TypeError) as error:
            unreal.log_warning(f'Could not read the live texture diagnostics: {error}')
    REPORT['last_edit_revision'] = revision
    STATE['converge_until'] = time.monotonic() + .25


def finish(error=None):
    if error:
        REPORT['error'] = str(error)
        unreal.log_error(str(error))
    REPORT['success'] = error is None
    try:
        write_report('capture.json', REPORT)
        if LIVE:
            write_live_status('error' if error else 'stopped')
    finally:
        unreal.unregister_slate_post_tick_callback(STATE['callback'])
        unreal.EditorPythonScripting.set_keep_python_script_alive(False)


def tick(_delta):
    if STATE['in_tick']:
        return
    STATE['in_tick'] = True
    try:
        now = time.monotonic()
        if LIVE and (OUTPUT / 'live-stop').is_file():
            finish()
            return
        if STATE['phase'] != 'live' and now - STATE['started'] > 360:
            raise TimeoutError('Timed out waiting for the Unreal rendering viewport.')
        if STATE['phase'] in ('warmup', 'wait') or (LIVE and now < STATE.get('converge_until', 0)):
            STATE['levels'].editor_invalidate_viewports()
        if now < STATE['next']:
            return
        if STATE['phase'] == 'setup':
            setup()
        elif STATE['phase'] == 'live':
            STATE['next'] = now + 1 / 30
            tick_live()
        elif STATE['phase'] == 'warmup':
            lods = character_lods()
            if 'expected_lods' in STATE and lods != STATE['expected_lods']:
                if now < STATE['lod_deadline']:
                    STATE['next'] = now + .25
                    return
                raise RuntimeError(f'Unreal did not settle at the requested character LODs: {lods}.')
            capture_settings()
            if LIVE:
                write_live_frame(0)
                publish_live_frame()
                STATE.update(phase='live', next=now)
                return
            filename = OUTPUT / 'render.png'
            task = unreal.AutomationLibrary.take_high_res_screenshot(*STATE['size'], str(filename),
                                                                    camera=STATE['camera'], delay=0.5)
            if not task.is_valid_task():
                raise RuntimeError('Unreal did not supply a live viewport screenshot task.')
            STATE.update(task=task, filename=filename, phase='wait', next=now + 1)
        elif STATE['task'].is_task_done() and STATE['filename'].is_file():
            image = STATE['filename'].read_bytes()
            if len(image) < 57 or image[:8] != b'\x89PNG\r\n\x1a\n' or image[12:16] != b'IHDR' or \
                    image[-8:-4] != b'IEND' or struct.unpack('>II', image[16:24]) != STATE['size']:
                raise RuntimeError('Unreal returned an incomplete or incorrectly sized render PNG.')
            read_character_diagnostics()
            REPORT.update(width=STATE['size'][0], height=STATE['size'][1], sha256=hashlib.sha256(image).hexdigest())
            finish()
    except Exception as error:
        unreal.log_error(traceback.format_exc())
        finish(error)
    finally:
        STATE['in_tick'] = False


if LIVE:
    write_live_status('starting')
unreal.EditorPythonScripting.set_keep_python_script_alive(True)
STATE['callback'] = unreal.register_slate_post_tick_callback(tick)
