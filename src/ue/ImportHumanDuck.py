"""Import one HumanDuck package into the current Unreal project as a MetaHuman Character."""

import hashlib
import json
import math
import os
import re
from runpy import run_path
import struct
import tempfile
import traceback
import unicodedata
import zipfile
from pathlib import Path

import unreal

mount_preview_project = run_path(str(Path(__file__).with_name('HumanDuckProjectContent.py')))['mount_preview_project']


TEXTURE_INDEX = 'material_textures.json'
TEXTURE_LIMIT = 64 * 1024 * 1024
TEXTURE_SLOTS = {f'{region}_{kind}' for region in ('face', 'body') for kind in ('base_color', 'normal', 'roughness')}
EXPRESSION_TEXTURE_SLOTS = {f'face_delta_{kind}_{group}' for kind in ('color', 'normal') for group in range(1, 4)}
CAVITY_TEXTURE_SLOTS = {'face_cavity', 'body_cavity'}
TEXTURE_SLOT_COUNT = len(TEXTURE_SLOTS | EXPRESSION_TEXTURE_SLOTS | CAVITY_TEXTURE_SLOTS)


def local_object_path(path):
    return (isinstance(path, str) and 1 <= len(path) <= 512 and
            re.fullmatch(r'/[\w-]+(?:/[\w-]+)+\.[\w-]+', path) is not None)

def needs_eye_palette(eye):
    if not isinstance(eye, dict):
        return False
    tint = eye.get('tint')
    return ('primary_palette_uv' in eye or 'secondary_palette_uv' in eye or
            isinstance(tint, dict) and any(type(value) in (float, int) and value > 1 for value in tint.values()))


def native_groom(value):
    if value is None:
        return None
    if not isinstance(value, dict) or not {'groom'} <= value.keys() <= {
            'groom', 'source_mesh', 'matching_section', 'hair_color', 'hair_base', 'ombre', 'highlights'}:
        raise ValueError('Invalid HumanDuck local Groom fields.')

    def asset_path(path):
        if not local_object_path(path):
            raise ValueError('Expected a fully qualified local Unreal object path for Groom or source mesh.')
        return path

    def fraction(number):
        return type(number) in (int, float) and math.isfinite(number) and 0 <= number <= 1

    def color(rgb):
        return isinstance(rgb, list) and len(rgb) == 3 and all(map(fraction, rgb))

    groom_path = asset_path(value['groom'])
    source_path = value.get('source_mesh')
    if source_path is not None:
        asset_path(source_path)
    section = value.get('matching_section', 0)
    if type(section) is not int or not 0 <= section <= 63:
        raise ValueError('The Groom scalp section must be an integer between 0 and 63.')
    if 'hair_color' in value and not color(value['hair_color']):
        raise ValueError('Invalid linear RGB value for Groom hair color.')
    if 'hair_base' in value:
        base = value['hair_base']
        numeric = {'melanin', 'redness', 'roughness', 'whiteness', 'lightness'}
        if (not isinstance(base, dict) or not base or not base.keys() <= numeric | {'dye_color'} or
                ('melanin' in base) != ('redness' in base) or
                not all(fraction(base[key]) for key in base.keys() & numeric) or
                'dye_color' in base and not color(base['dye_color'])):
            raise ValueError('Invalid local Groom base material settings.')
    if 'ombre' in value:
        ombre = value['ombre']
        if (not isinstance(ombre, dict) or set(ombre) != {'enabled', 'color', 'shift', 'contrast', 'intensity'} or
                type(ombre['enabled']) is not bool or not color(ombre['color']) or
                not all(fraction(ombre[key]) for key in ('shift', 'contrast', 'intensity'))):
            raise ValueError('Invalid local Groom ombré settings.')
    if 'highlights' in value:
        highlights = value['highlights']
        numeric = ('melanin', 'redness', 'blending', 'intensity')
        if (not isinstance(highlights, dict) or set(highlights) != {'enabled', 'color', 'variation', *numeric} or
                type(highlights['enabled']) is not bool or not color(highlights['color']) or
                not all(fraction(highlights[key]) for key in numeric) or
                type(highlights['variation']) is not int or not 0 <= highlights['variation'] <= 3):
            raise ValueError('Invalid local Groom highlights settings.')
    if os.environ.get('HUMANDUCK_UE_ASSEMBLE') != '1':
        raise RuntimeError('Use -Assemble to attach a local Groom to the fitted face.')
    library = getattr(unreal, 'HumanDuckOfflineAssemblyLibrary', None)
    groom_type = getattr(unreal, 'GroomAsset', None)
    if not hasattr(library, 'assemble_with_native_groom') or groom_type is None:
        raise RuntimeError('Install the current HumanDuck Offline Assembly plugin and enable HairStrands in the local UE project.')
    if 'highlights' in value and not (hasattr(library, 'supports_groom_highlights') and library.supports_groom_highlights()):
        raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to use local Groom highlights.')
    groom = unreal.load_object(None, groom_path)
    if not isinstance(groom, groom_type):
        raise ValueError(f'Missing local Groom asset or wrong asset type: {groom_path}. Import or enable the asset in this UE project.')
    source = unreal.load_object(None, source_path) if source_path else None
    if source_path and not isinstance(source, unreal.SkeletalMesh):
        raise ValueError(f'Missing local Groom source skeletal mesh or wrong asset type: {source_path}.')
    style = {key: value[key] for key in ('hair_color', 'hair_base', 'ombre', 'highlights') if key in value}
    return groom, source, section, json.dumps(style, separators=(',', ':'), allow_nan=False)


def native_outfit(value):
    if value is None:
        return None
    if not isinstance(value, dict) or not {'asset'} <= value.keys() <= {'asset', 'source_size', 'prune_skin_weights'}:
        raise ValueError('Invalid HumanDuck local Outfit fields.')
    path = value['asset']
    if not local_object_path(path):
        raise ValueError('Expected a fully qualified local Unreal object path for Outfit.')
    size = value.get('source_size', '')
    if 'source_size' in value and (not isinstance(size, str) or not size or size != size.strip() or size.casefold() == 'none' or
                                   any(c in '/\\:' or unicodedata.category(c) in ('Cc', 'Cf', 'Cs', 'Zl', 'Zp') for c in size) or
                                   len(size.encode('utf-16-le')) > 128):
        raise ValueError('Invalid local Outfit source size.')
    prune = value.get('prune_skin_weights')
    if 'prune_skin_weights' in value and type(prune) is not bool:
        raise ValueError('Outfit prune_skin_weights must be a boolean.')
    if os.environ.get('HUMANDUCK_UE_ASSEMBLE') != '1':
        raise RuntimeError('Use -Assemble to fit a local Outfit to the imported character.')
    library = getattr(unreal, 'HumanDuckOfflineAssemblyLibrary', None)
    if not hasattr(library, 'assemble_with_native_wardrobe'):
        raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to fit a local Outfit.')
    source = unreal.load_object(None, path)
    if source is None or source.get_class().get_name() != 'ChaosOutfitAsset':
        raise ValueError(f'Missing local Chaos Outfit asset or wrong asset type: {path}.')
    return path, size, prune


def native_outfit_fitting(value, version):
    names = {'prune_skin_weights': 'PruneSkinWeights', 'relax_skin_weights': 'RelaxSkinWeights'}
    required = 'relax_skin_weights'
    if version >= 7:
        names['hammer_skin_weights'] = 'HammerSkinWeights'
        required = 'hammer_skin_weights'
    if version >= 8:
        names['clamp_skin_weights'] = 'ClampSkinWeights'
        required = 'clamp_skin_weights'
    if version >= 9:
        names['custom_region_resizing'] = 'CustomRegionResizing'
        required = 'custom_region_resizing'
    if version >= 10:
        names['resize_uvs'] = 'ResizeUVs'
        required = 'resize_uvs'
    if version >= 11:
        names['normalize_skin_weights'] = 'NormalizeSkinWeights'
        required = 'normalize_skin_weights'
    if (not isinstance(value, dict) or (required not in value if version != 12 else not (value.keys() - {'prune_skin_weights'})) or
            not value.keys() <= names.keys() or any(type(option) is not bool for option in value.values())):
        raise ValueError('Invalid HumanDuck Outfit fitting overrides.')
    return {names[name]: option for name, option in value.items()}


def native_outfit_palette(value):
    if (not isinstance(value, dict) or value.keys() != {'wardrobe_item', 'overrides'} or
            not local_object_path(value['wardrobe_item']) or not isinstance(value['overrides'], list) or
            not 1 <= len(value['overrides']) <= 64):
        raise ValueError('Invalid HumanDuck Outfit palette.')
    seen = set()
    bindings = set()
    for override in value['overrides']:
        if not isinstance(override, dict) or override.keys() != {'id', 'slot', 'parameter', 'color'}:
            raise ValueError('Invalid HumanDuck Outfit color fields.')
        for field in ('id', 'slot', 'parameter'):
            key = override[field]
            if (not isinstance(key, str) or not 1 <= len(key) <= 128 or not key.strip() or key.casefold() == 'none' or
                    any(unicodedata.category(char) in ('Cc', 'Cs') for char in key)):
                raise ValueError('Invalid HumanDuck Outfit color identity.')
        identifier = override['id'].casefold()
        binding = (override['slot'].casefold(), override['parameter'].casefold())
        color = override['color']
        if (identifier in seen or binding in bindings or not isinstance(color, list) or len(color) != 4 or
                not all(type(channel) in (int, float) and 0 <= channel <= maximum
                        for channel, maximum in zip(color, (65504, 65504, 65504, 1)))):
            raise ValueError('Invalid or repeated HumanDuck Outfit color.')
        seen.add(identifier)
        bindings.add(binding)
    return json.dumps(value, separators=(',', ':'), allow_nan=False)


def native_cloth(value):
    if not isinstance(value, dict) or value.keys() != {'asset'} or not local_object_path(value['asset']):
        raise ValueError('Expected a fully qualified local Unreal object path for Cloth.')
    if os.environ.get('HUMANDUCK_UE_ASSEMBLE') != '1':
        raise RuntimeError('Use -Assemble to attach authored local Cloth to the imported character.')
    library = getattr(unreal, 'HumanDuckOfflineAssemblyLibrary', None)
    if not hasattr(library, 'assemble_with_native_cloth'):
        raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to attach local Cloth.')
    path = value['asset']
    source = unreal.load_object(None, path)
    if source is None or source.get_class().get_name() != 'ChaosClothAsset':
        raise ValueError(f'Missing local Chaos Cloth asset or wrong asset type: {path}.')
    return path


def native_material_instances(value, library):
    if not isinstance(value, dict):
        raise ValueError('Expected local material instance overrides in the HumanDuck package.')
    if not hasattr(library, 'validate_material_instances') or not hasattr(library, 'set_material_instances'):
        raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to use local material instances.')
    encoded = json.dumps(value, separators=(',', ':'), allow_nan=False)
    error = library.validate_material_instances(encoded)
    if error:
        raise ValueError(f'Invalid local material instances: {error}')
    return encoded


def material_textures(archive, files, checksum):
    if checksum is None:
        return None
    if not isinstance(checksum, str) or re.fullmatch(r'[a-fA-F0-9]{64}', checksum) is None:
        raise ValueError('Invalid HumanDuck material texture index checksum.')
    if TEXTURE_INDEX not in files or not 8 <= archive.getinfo(TEXTURE_INDEX).file_size <= 8 * 1024:
        raise ValueError('Invalid HumanDuck material texture index size.')
    data = archive.read(TEXTURE_INDEX)
    if hashlib.sha256(data).hexdigest() != checksum.lower():
        raise ValueError('HumanDuck material texture index hash mismatch.')
    index = json.loads(data)
    if (not isinstance(index, dict) or type(index.get('version')) is not int or index['version'] not in (1, 2, 3, 4) or
            type(index.get('enabled')) is not bool or not isinstance(index.get('items'), list)):
        raise ValueError('Unsupported HumanDuck material texture index.')
    animated = 'expression_enabled' in index
    keys = {'version', 'enabled', 'items'} | ({'expression_enabled'} if animated else set())
    slots = TEXTURE_SLOTS | (EXPRESSION_TEXTURE_SLOTS if animated else set())
    if index['version'] >= 3:
        slots |= CAVITY_TEXTURE_SLOTS
    if set(index) != keys or (animated and type(index['expression_enabled']) is not bool) or not 1 <= len(index['items']) <= len(slots):
        raise ValueError('Unsupported HumanDuck material texture fields.')
    seen = set()
    decoded = 0
    has_packed_cavity = False
    for item in index['items']:
        if not isinstance(item, dict):
            raise ValueError('Invalid HumanDuck material texture entry.')
        packed = 'cavity_encoding' in item
        item_keys = {'slot', 'file', 'name', 'sha256', 'width', 'height'} | ({'cavity_encoding'} if packed else set())
        if set(item) != item_keys:
            raise ValueError('Invalid HumanDuck material texture entry.')
        slot, file, name, digest, width, height = (item[key] for key in ('slot', 'file', 'name', 'sha256', 'width', 'height'))
        if (not isinstance(slot, str) or slot not in slots or slot in seen or
                file not in (f'material_textures/{slot}.png', f'material_textures/{slot}.jpg') or file not in files or
                not 16 <= archive.getinfo(file).file_size <= TEXTURE_LIMIT or
                not isinstance(name, str) or not 1 <= len(name) <= 180 or not name.strip() or re.search(r'[\x00-\x1f<>:"/\\|?*]', name) or
                not isinstance(digest, str) or re.fullmatch(r'[a-fA-F0-9]{64}', digest) is None or
                type(width) is not int or type(height) is not int or not 1 <= width <= 8192 or not 1 <= height <= 8192):
            raise ValueError('Invalid HumanDuck material texture path, dimensions, or checksum.')
        if packed and (slot not in CAVITY_TEXTURE_SLOTS or type(item['cavity_encoding']) is not int or item['cavity_encoding'] != 1):
            raise ValueError('Invalid Creator packed cavity encoding.')
        has_packed_cavity |= packed
        seen.add(slot)
        decoded += 4 * width * height
    if decoded > 384 * 1024 * 1024:
        raise ValueError('HumanDuck material textures exceed the decoded size budget.')
    version = 4 if has_packed_cavity else 3 if seen & CAVITY_TEXTURE_SLOTS else 2 if seen & EXPRESSION_TEXTURE_SLOTS else 1
    if index['version'] != version or animated != bool(seen & EXPRESSION_TEXTURE_SLOTS):
        raise ValueError('HumanDuck texture index version does not match its texture slots.')
    return index


def texture_dimensions(path):
    with open(path, 'rb') as file:
        if path.endswith('.png'):
            signature = file.read(24)
            if len(signature) == 24 and signature[:16] == b'\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR':
                return struct.unpack('>II', signature[16:])
        elif file.read(2) == b'\xff\xd8':
            while file.read(1) == b'\xff':
                marker = file.read(1)
                while marker == b'\xff':
                    marker = file.read(1)
                size = file.read(2)
                if len(size) != 2 or marker in (b'', b'\xda', b'\xd9'):
                    break
                length = int.from_bytes(size, 'big')
                if length < 2:
                    break
                if marker[0] in (0xc0, 0xc1, 0xc2, 0xc3, 0xc5, 0xc6, 0xc7, 0xc9, 0xca, 0xcb, 0xcd, 0xce, 0xcf):
                    frame = file.read(5) if length >= 7 else b''
                    if len(frame) == 5:
                        height, width = struct.unpack('>HH', frame[1:])
                        return width, height
                    break
                file.seek(length - 2, os.SEEK_CUR)
    raise ValueError('Invalid HumanDuck PNG or JPEG texture header.')


def valid_fraction(number):
    return type(number) in (int, float) and 0 <= number <= 1 and math.isfinite(number)


def mouth_appearance(value):
    if value is None:
        return None
    keys = {'teeth_color', 'gum_color', 'plaque_color', 'plaque_amount',
            'lash_style', 'lashes_enabled', 'lash_dye_color', 'lash_roughness'}
    if not isinstance(value, dict) or set(value) != keys:
        raise ValueError('Invalid HumanDuck mouth appearance fields.')

    def color(key):
        rgb = value[key]
        if not isinstance(rgb, list) or len(rgb) != 3 or not all(map(valid_fraction, rgb)):
            raise ValueError(f'Invalid linear RGB value for {key}.')
        return unreal.LinearColor(float(rgb[0]), float(rgb[1]), float(rgb[2]), 1.0)

    style = value['lash_style']
    enabled = value['lashes_enabled']
    if type(style) is not int or not 0 <= style <= 6 or type(enabled) is not bool:
        raise ValueError('Invalid HumanDuck eyelash style or enabled state.')
    if not valid_fraction(value['plaque_amount']) or not valid_fraction(value['lash_roughness']):
        raise ValueError('Invalid HumanDuck plaque amount or eyelash roughness.')
    return (color('teeth_color'), color('gum_color'), color('plaque_color'), float(value['plaque_amount']),
            style, enabled, color('lash_dye_color'), float(value['lash_roughness']))


def lash_pigment(value, appearance):
    if value is None:
        return None
    if appearance is None or not isinstance(value, dict) or set(value) != {'dye_color', 'melanin', 'redness'}:
        raise ValueError('Invalid HumanDuck eyelash pigment metadata.')
    dye = value['dye_color']
    if not isinstance(dye, list) or len(dye) != 3 or not all(map(valid_fraction, dye)) or \
            not all(valid_fraction(value[key]) for key in ('melanin', 'redness')):
        raise ValueError('Invalid HumanDuck eyelash pigment values.')
    return value


def import_character(package, result, owned_outfit):
    assembling = os.environ.get('HUMANDUCK_UE_ASSEMBLE') == '1'
    lod_argument = os.environ.get('HUMANDUCK_UE_MINIMUM_LOD')
    if lod_argument is not None and (not assembling or lod_argument not in ('0', '2', '4')):
        raise ValueError('Minimum assembly LOD must be 0, 2 or 4 and requires -Assemble.')
    minimum_lod = int(lod_argument or '0')
    limit = 256 * 1024 * 1024
    wardrobe_limit = 96 * 1024 * 1024
    expected = {'character.json', 'head.dna', 'body.dna'}
    if package.stat().st_size > 2 * limit + wardrobe_limit + TEXTURE_SLOT_COUNT * TEXTURE_LIMIT + 1024 * 1024:
        raise ValueError('HumanDuck package is too large.')
    with zipfile.ZipFile(package) as archive, tempfile.TemporaryDirectory(prefix='humanduck-') as staging:
        entries = archive.infolist()
        files = {entry.filename for entry in entries}
        if len(entries) != len(files) or not expected <= files or len(files) > len(expected) + TEXTURE_SLOT_COUNT + 2:
            raise ValueError('HumanDuck package must contain the manifest and both DNA files.')
        if archive.getinfo('character.json').file_size > 64 * 1024:
            raise ValueError('HumanDuck package manifest is too large.')
        manifest = json.loads(archive.read('character.json'))
        version = manifest['version']
        if type(version) is not int or not 1 <= version <= 12:
            raise ValueError('Unsupported HumanDuck package version.')
        has_cloth = 'cloth_asset' in manifest
        if (version == 1 and has_cloth) or (version == 2 and not has_cloth) or (has_cloth and 'outfit_asset' in manifest):
            raise ValueError('Invalid HumanDuck package version or Cloth and Outfit combination.')
        if version < 4 and (version == 3) != ('material_instances' in manifest):
            raise ValueError('HumanDuck material instances require a version 3 or newer package.')
        if minimum_lod and (has_cloth or manifest.get('groom_asset') is not None or manifest.get('outfit_asset') is not None):
            raise ValueError('External native Groom, Outfit and Cloth require the full-detail assembly profile (minimum LOD 0).')
        appearance = mouth_appearance(manifest.get('mouth_appearance'))
        pigment = lash_pigment(manifest.get('lash_pigment'), appearance)
        surface = manifest.get('surface_appearance')
        wardrobe_hash = manifest.get('wardrobe_sha256')
        wardrobe_version = manifest.get('wardrobe_version', 1)
        if type(wardrobe_version) is not int or wardrobe_version not in (1, 2, 3, 4, 5, 6) or (
                wardrobe_version > 1 and wardrobe_hash is None):
            raise ValueError('Invalid HumanDuck wardrobe version or missing wardrobe payload.')
        groom_descriptor = manifest.get('groom_asset')
        linked_hair_base = isinstance(groom_descriptor, dict) and 'hair_base' in groom_descriptor
        has_hair_material = wardrobe_version == 4 or linked_hair_base
        has_eye_palette = isinstance(surface, dict) and any(needs_eye_palette(surface.get(key)) for key in ('left_eye', 'right_eye'))
        outfit_descriptor = manifest.get('outfit_asset')
        has_outfit_prune = isinstance(outfit_descriptor, dict) and 'prune_skin_weights' in outfit_descriptor
        has_outfit_fitting = 'outfit_fitting' in manifest
        has_outfit_palette = 'outfit_palette' in manifest
        if (version == 12) != has_outfit_palette or (has_outfit_palette and not isinstance(outfit_descriptor, dict)):
            raise ValueError('The package version or native Outfit does not match its palette overrides.')
        if (version < 12 and (version == 5) != has_outfit_prune) or (has_outfit_prune and has_outfit_fitting):
            raise ValueError('The package version does not match its Outfit skin-weight override.')
        if (version < 12 and (version >= 6) != has_outfit_fitting) or (has_outfit_fitting and not isinstance(outfit_descriptor, dict)):
            raise ValueError('The package version or native Outfit does not match its fitting overrides.')
        outfit_fitting = native_outfit_fitting(manifest['outfit_fitting'], version) if has_outfit_fitting else None
        outfit_palette = native_outfit_palette(manifest['outfit_palette']) if has_outfit_palette else None
        if version < 5 and (version == 4) != (has_hair_material or has_eye_palette):
            raise ValueError('The package version does not match its advanced appearance payload.')
        textures_hash = manifest.get('material_texture_sha256')
        textures = material_textures(archive, files, textures_hash)
        if textures is not None:
            expected |= {TEXTURE_INDEX, *(item['file'] for item in textures['items'])}
        if wardrobe_hash is not None:
            expected.add('wardrobe.json')
        if files != expected:
            raise ValueError('HumanDuck package contains unexpected or missing files.')
        if (wardrobe_hash is None) != ('wardrobe.json' not in files):
            raise ValueError('HumanDuck wardrobe manifest and payload must be present together.')
        library = getattr(unreal, 'HumanDuckOfflineAssemblyLibrary', None)
        if has_outfit_prune and not hasattr(library, 'assemble_with_native_wardrobe_prune'):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.7 or later to import the Outfit skin-weight override.')
        if has_outfit_fitting and not hasattr(library, 'assemble_with_native_wardrobe_fitting'):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.8 or later to import the Outfit fitting overrides.')
        if version == 7 and not (hasattr(library, 'supports_outfit_hammer') and library.supports_outfit_hammer()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.9 or later to import the Outfit hammer override.')
        if version == 8 and not (hasattr(library, 'supports_outfit_clamp') and library.supports_outfit_clamp()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.10 or later to import the Outfit clamp override.')
        if version == 9 and not (hasattr(library, 'supports_outfit_custom_region') and library.supports_outfit_custom_region()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.11 or later to import the Outfit custom region override.')
        if version == 10 and not (hasattr(library, 'supports_outfit_uv_resize') and library.supports_outfit_uv_resize()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.12 or later to import the Outfit Resize UVs override.')
        if version == 11 and not (hasattr(library, 'supports_outfit_normalize') and library.supports_outfit_normalize()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.13 or later to import the Outfit Normalize Skin Weights override.')
        if has_outfit_palette and not hasattr(library, 'assemble_with_native_wardrobe_palette'):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.15 or later to import Outfit colors.')
        if has_hair_material and not (hasattr(library, 'supports_hair_base_material') and library.supports_hair_base_material()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.6 or later to import hair base material settings.')
        if has_eye_palette and not (hasattr(library, 'supports_eye_palette_coordinates') and library.supports_eye_palette_coordinates()):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.6 or later to import the eye preset palette coordinates.')
        if minimum_lod and not hasattr(library, 'assemble_with_minimum_lod'):
            raise RuntimeError('Install HumanDuck Offline Assembly 2.5 or later to select a minimum assembly LOD.')
        material_links = manifest.get('material_instances')
        project_content = None
        if wardrobe_version >= 5 or any(name in manifest for name in
                                        ('groom_asset', 'outfit_asset', 'cloth_asset', 'material_instances')):
            project_content = mount_preview_project()
            if project_content is not None:
                project_content.validate(manifest)
                result['preview_content_mounts'] = sorted(project_content.mounted)
        instances = native_material_instances(material_links, library) if 'material_instances' in manifest else None
        use_source_materials = instances is None or not material_links['enabled'] or material_links['inherit_ui_and_source']
        if appearance is not None and not hasattr(library, 'set_mouth_appearance'):
            raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import mouth appearance.')
        if surface is not None:
            if not isinstance(surface, dict):
                raise ValueError('Invalid HumanDuck surface appearance.')
            if not hasattr(library, 'set_surface_appearance'):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import surface appearance.')
        if wardrobe_hash is not None:
            if not isinstance(wardrobe_hash, str) or re.fullmatch(r'[a-fA-F0-9]{64}', wardrobe_hash) is None:
                raise ValueError('Invalid HumanDuck wardrobe checksum.')
            if not assembling:
                raise RuntimeError('Use -Assemble to import a HumanDuck package containing wardrobe meshes.')
            if not hasattr(library, 'assemble_with_wardrobe'):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import wardrobe meshes.')
            if wardrobe_version == 2:
                if not (hasattr(library, 'supports_facial_wardrobe') and library.supports_facial_wardrobe()):
                    raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import facial wardrobe meshes.')
            if wardrobe_version == 3:
                if not (hasattr(library, 'supports_native_facial_groom') and library.supports_native_facial_groom()):
                    raise RuntimeError('Install HumanDuck Offline Assembly 2.4 or later to assemble native facial Grooms.')
            if wardrobe_version >= 5:
                if minimum_lod:
                    raise ValueError('Authored wardrobe Grooms require the full-detail assembly profile (minimum LOD 0).')
                if not (hasattr(library, 'supports_authored_wardrobe_groom') and library.supports_authored_wardrobe_groom()):
                    raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to assemble authored wardrobe Grooms.')
            if wardrobe_version == 6 and not (hasattr(library, 'supports_authored_groom_style') and library.supports_authored_groom_style()):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import authored Groom styling.')
            if wardrobe_version > 1:
                result['wardrobe_version'] = wardrobe_version
        active_slots = set()
        if textures is not None and use_source_materials:
            for item in textures['items']:
                slot = item['slot']
                enabled = textures['expression_enabled'] if slot in EXPRESSION_TEXTURE_SLOTS else textures['enabled']
                if enabled:
                    active_slots.add(slot)
        if active_slots:
            if not assembling:
                raise RuntimeError('Use -Assemble to import a HumanDuck package containing active local textures.')
            if not hasattr(library, 'assemble_with_local_assets'):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import local textures.')
            if active_slots.intersection(EXPRESSION_TEXTURE_SLOTS) and not (
                    hasattr(library, 'supports_animated_face_maps') and library.supports_animated_face_maps()):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import expression textures.')
            if active_slots.intersection(CAVITY_TEXTURE_SLOTS) and not (
                    hasattr(library, 'supports_cavity_textures') and library.supports_cavity_textures()):
                raise RuntimeError('Install the current HumanDuck Offline Assembly plugin to import cavity textures.')
        groom = native_groom(manifest.get('groom_asset'))
        if groom is not None:
            result['groom_asset'] = manifest['groom_asset']
        outfit = native_outfit(manifest.get('outfit_asset'))
        if outfit is not None:
            result['outfit_asset'] = manifest['outfit_asset']
        cloth = native_cloth(manifest['cloth_asset']) if has_cloth else None
        if cloth is not None:
            result['cloth_asset'] = manifest['cloth_asset']

        def extract(name, digest_hex, minimum, maximum):
            entry = archive.getinfo(name)
            if not minimum <= entry.file_size <= maximum:
                raise ValueError(f'Invalid size for {name}.')
            path = Path(staging) / name
            path.parent.mkdir(parents=True, exist_ok=True)
            digest = hashlib.sha256()
            with archive.open(entry) as source, path.open('wb') as target:
                while chunk := source.read(128 * 1024):
                    digest.update(chunk)
                    target.write(chunk)
            if path.stat().st_size != entry.file_size or digest.hexdigest() != digest_hex.lower():
                raise ValueError(f'Package hash mismatch for {name}.')
            return str(path)

        def extract_hashed(name, checksum, minimum, maximum):
            path = extract(name, manifest[checksum], minimum, maximum)
            result[checksum] = manifest[checksum].lower()
            return path

        head = extract_hashed('head.dna', 'head_sha256', 7, limit)
        body = extract_hashed('body.dna', 'body_sha256', 7, limit)
        wardrobe = extract_hashed('wardrobe.json', 'wardrobe_sha256', 2, wardrobe_limit) if wardrobe_hash is not None else None
        if wardrobe_version >= 5 and project_content is not None:
            with open(wardrobe, encoding='utf-8') as payload:
                project_content.validate_authored_grooms(json.load(payload))
        active_textures = {}
        if textures is not None:
            for item in textures['items']:
                path = extract(item['file'], item['sha256'], 16, TEXTURE_LIMIT)
                if texture_dimensions(path) != (item['width'], item['height']):
                    raise ValueError(f'Image dimensions do not match the HumanDuck manifest: {item["name"]}.')
                if item['slot'] in active_slots:
                    slot = item['slot']
                    if slot in CAVITY_TEXTURE_SLOTS and 'cavity_encoding' not in item and getattr(
                            library, 'supports_cavity_visibility', lambda: False)():
                        slot += '_visibility'
                    active_textures[slot] = path
            result['material_texture_sha256'] = textures_hash.lower()
            result['material_textures'] = textures
        unreal.log('HumanDuck verified and staged the local DNA and optional appearance files.')
        folder = '/Game/HumanDuck'
        name = re.sub(r'[^A-Za-z0-9_]+', '_', manifest['name']).strip('_')[:60] or 'HumanDuckCharacter'
        tools = unreal.AssetToolsHelpers.get_asset_tools()
        _, name = tools.create_unique_asset_name(f'{folder}/HD_{name}', '')
        if outfit is not None:
            asset_path = f'{folder}/{name}'
            output = f'{asset_path}_Assembled'
            content = Path(unreal.Paths.project_content_dir()).resolve()
            output_directory = content / 'HumanDuck' / f'{name}_Assembled'
            asset_files = [content / 'HumanDuck' / f'{name}{suffix}' for suffix in ('.uasset', '.uexp', '.ubulk', '.uptnl')]
            if (not output_directory.resolve().is_relative_to(content) or os.path.lexists(output_directory) or
                    any(os.path.lexists(item) for item in asset_files) or
                    unreal.EditorAssetLibrary.does_directory_exist(output)):
                raise RuntimeError(f'Expected an unused project assembly directory at {output}.')
            run = Path(os.environ['HUMANDUCK_UE_REPORT'])
            with run.with_suffix('.owner.json').open('x', encoding='utf-8') as owner:
                json.dump({'run': run.stem, 'asset_name': name}, owner)
            owned_outfit.extend((asset_path, output, output_directory))
        unreal.log(f'HumanDuck is creating the MetaHuman Character {name}.')
        asset = tools.create_asset(name, folder, unreal.MetaHumanCharacter, unreal.MetaHumanCharacterFactoryNew())
        subsystem = unreal.get_editor_subsystem(unreal.MetaHumanCharacterEditorSubsystem)
        if asset is None or subsystem is None or not subsystem.try_add_object_to_edit(asset):
            raise RuntimeError('Could not open the new MetaHuman Character for editing.')
        try:
            unreal.log('HumanDuck is importing the local head and body rigs.')
            code = subsystem.import_body_whole_rig(asset, body, head)
            result['body_whole_rig'] = str(code)
            if code != unreal.ImportErrorCode.SUCCESS:
                raise RuntimeError(f'Body import failed: {code}')
            params = unreal.ImportFromDNAParams()
            params.set_editor_property('import_whole_rig', True)
            code = subsystem.import_from_face_dna(asset, head, params)
            result['face_whole_rig'] = str(code)
            if code != unreal.ImportErrorCode.SUCCESS:
                raise RuntimeError(f'Face import failed: {code}')
        finally:
            subsystem.remove_object_to_edit(asset)

        if appearance is not None:
            if not library.set_mouth_appearance(asset, *appearance):
                raise RuntimeError('Could not apply the imported tooth and eyelash appearance.')
            result['mouth_appearance'] = manifest['mouth_appearance']
        if pigment is not None:
            setter = getattr(library, 'set_lash_pigment', None)
            transfer = 'effective_dye'
            if callable(setter):
                dye = unreal.LinearColor(*pigment['dye_color'], 1.0)
                if not setter(asset, dye, pigment['melanin'], pigment['redness']):
                    raise RuntimeError('Could not apply the imported native eyelash pigment.')
                transfer = 'native_parameters'
            result['lash_pigment'] = {**pigment, 'transfer': transfer}
        if surface is not None:
            error = library.set_surface_appearance(asset, json.dumps(surface, separators=(',', ':'), allow_nan=False))
            if error:
                raise RuntimeError(f'Could not apply the imported surface appearance: {error}')
            result['surface_appearance'] = surface
        if instances is not None:
            error = library.set_material_instances(asset, instances)
            if error:
                raise RuntimeError(f'Could not store the local material instance overrides: {error}')
            result['material_instances'] = material_links
        defer_character_save = (wardrobe_version >= 3 or linked_hair_base or
                                has_outfit_prune or has_outfit_fitting or has_outfit_palette or minimum_lod != 0)
        if not defer_character_save and not unreal.EditorAssetLibrary.save_loaded_asset(asset, only_if_is_dirty=False):
            raise RuntimeError('Could not save the imported MetaHuman Character.')
        result['asset'] = asset.get_path_name()
        if assembling:
            unreal.log(f'HumanDuck assembling {result["asset"]} with local DNA and materials.')
            styles = None
            if minimum_lod:
                blueprint, error = library.assemble_with_minimum_lod(asset, wardrobe or '', active_textures, minimum_lod)
            elif cloth is not None:
                groom_args = groom if groom is not None else (None, None, 0, '')
                blueprint, styles, simulated, error = library.assemble_with_native_cloth(
                    asset, wardrobe or '', active_textures, *groom_args, cloth)
                result['cloth_simulation'] = list(simulated)
            elif outfit is not None:
                groom_args = groom if groom is not None else (None, None, 0, '')
                outfit_path, source_size, prune = outfit
                if outfit_palette is not None:
                    fitting_options = outfit_fitting or ({'PruneSkinWeights': prune} if prune is not None else {})
                    blueprint, styles, outfits, error = library.assemble_with_native_wardrobe_palette(
                        asset, wardrobe or '', active_textures, *groom_args, outfit_path, source_size, fitting_options, outfit_palette)
                elif outfit_fitting is not None:
                    blueprint, styles, outfits, error = library.assemble_with_native_wardrobe_fitting(
                        asset, wardrobe or '', active_textures, *groom_args, outfit_path, source_size, outfit_fitting)
                elif prune is None:
                    blueprint, styles, outfits, error = library.assemble_with_native_wardrobe(
                        asset, wardrobe or '', active_textures, *groom_args, outfit_path, source_size)
                else:
                    blueprint, styles, outfits, error = library.assemble_with_native_wardrobe_prune(
                        asset, wardrobe or '', active_textures, *groom_args, outfit_path, source_size, prune)
                result['outfit_fit'] = list(outfits)
            elif groom is not None:
                blueprint, styles, error = library.assemble_with_native_groom(asset, wardrobe or '', active_textures, *groom)
            elif active_textures:
                blueprint, error = library.assemble_with_local_assets(asset, wardrobe or '', active_textures)
            else:
                blueprint, error = (library.assemble_with_wardrobe(asset, wardrobe)
                                    if wardrobe is not None else library.assemble(asset))
            if styles is not None and groom is not None:
                result['groom_style_slots'] = [{'slot': int(slot), 'parameter': name, 'status': status}
                                               for slot, name, status in (item.split(':', 2) for item in styles)]
            if blueprint is None:
                raise RuntimeError(f'Offline assembly failed for {result["asset"]}: {error}')
            result['blueprint'] = blueprint.get_path_name()
            result['assembly_min_lod'] = minimum_lod
        if defer_character_save and not unreal.EditorAssetLibrary.save_loaded_asset(asset, only_if_is_dirty=False):
            raise RuntimeError('Could not save the MetaHuman Character after offline assembly.')
        result['success'] = True


if __name__ == '__main__':
    result = {'engine': unreal.SystemLibrary.get_engine_version(), 'success': False}
    report = Path(os.environ['HUMANDUCK_UE_REPORT'])
    owned_outfit = []
    try:
        if os.environ.get('HUMANDUCK_UE_ASSEMBLE') == '1' and not hasattr(unreal, 'HumanDuckOfflineAssemblyLibrary'):
            raise RuntimeError('Enable the HumanDuck Offline Assembly plugin in this Unreal project.')
        import_character(Path(os.environ['HUMANDUCK_UE_PACKAGE']), result, owned_outfit)
        unreal.log(f'HumanDuck imported {result["asset"]}')
    except Exception:
        result['error'] = traceback.format_exc()
        if owned_outfit:
            try:
                asset_path, output, output_directory = owned_outfit
                if (unreal.EditorAssetLibrary.does_directory_exist(output) and
                        not unreal.EditorAssetLibrary.delete_directory(output)):
                    raise RuntimeError(f'Could not remove the failed Outfit assembly at {output}.')
                if (unreal.EditorAssetLibrary.does_asset_exist(asset_path) and
                        not unreal.EditorAssetLibrary.delete_asset(asset_path)):
                    raise RuntimeError(f'Could not remove the failed Outfit Character at {asset_path}.')
                if output_directory.exists():
                    output_directory.rmdir()
                result['outfit_rollback'] = True
            except Exception:
                result['outfit_rollback_error'] = traceback.format_exc()
        raise
    finally:
        report.write_text(json.dumps(result, indent=2), encoding='utf-8')
