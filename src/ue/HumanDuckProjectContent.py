"""Read project assets in an isolated HumanDuck Lumen preview."""

import json
import os
from pathlib import Path
import re
import stat

import unreal


MANIFEST = 'HumanDuck-PreviewProject.json'
HOST_PREFIX = 'HumanDuck-Lumen-'
PACKAGE_FOLDER = re.compile(r'[\w-]+\Z')
REPARSE = stat.FILE_ATTRIBUTE_REPARSE_POINT


def read_json(path, limit):
    with path.open('rb') as stream:
        payload = stream.read(limit + 1)
    if len(payload) > limit:
        raise ValueError(f'Preview project metadata is too large: {path.name}.')
    return json.loads(payload)


def has_reparse(info):
    return bool(getattr(info, 'st_file_attributes', 0) & REPARSE) or stat.S_ISLNK(info.st_mode)


def first_reparse(directory):
    pending = [directory]
    while pending:
        with os.scandir(pending.pop()) as entries:
            for entry in entries:
                info = entry.stat(follow_symlinks=False)
                if has_reparse(info):
                    return Path(entry.path)
                if stat.S_ISDIR(info.st_mode):
                    pending.append(Path(entry.path))
    return None


def project_plugins(directory):
    names = set()
    pending = [directory]
    while pending:
        try:
            current = pending.pop()
            if has_reparse(current.lstat()):
                continue
            with os.scandir(current) as entries:
                for entry in entries:
                    info = entry.stat(follow_symlinks=False)
                    if has_reparse(info):
                        continue
                    if stat.S_ISDIR(info.st_mode):
                        pending.append(Path(entry.path))
                    elif entry.name.lower().endswith('.uplugin'):
                        names.add(Path(entry.name).stem.casefold())
        except OSError:
            continue
    return names


class PreviewProjectContent:
    def __init__(self):
        self.mounted = set()
        self.blocked = {'humanduck': 'the folder conflicts with the isolated HumanDuck assembly'}
        self.plugins = set()
        self.reason = 'select a local UE project in HumanDuck Export settings'

    def validate(self, fields):
        for name, paths in (('groom_asset', ('groom', 'source_mesh')),
                            ('outfit_asset', ('asset',)), ('outfit_palette', ('wardrobe_item',)),
                            ('cloth_asset', ('asset',))):
            descriptor = fields.get(name)
            if isinstance(descriptor, dict):
                for key in paths:
                    self.validate_path(descriptor.get(key))
        links = fields.get('material_instances')
        if isinstance(links, dict) and links.get('enabled') is True:
            slots = links.get('slots')
            if isinstance(slots, dict):
                for path in slots.values():
                    self.validate_path(path)

    def validate_wardrobe_file(self, path):
        fields = read_json(path, 97 * 1024 * 1024)
        if not isinstance(fields, dict):
            raise ValueError('Invalid live wardrobe payload.')
        self.validate(fields)
        self.validate_authored_grooms(fields.get('wardrobe'))

    def validate_authored_grooms(self, wardrobe):
        if not isinstance(wardrobe, dict) or wardrobe.get('version') not in (5, 6):
            return
        for item in wardrobe.get('items', []):
            groom = item.get('authored_groom') if isinstance(item, dict) else None
            if isinstance(groom, dict):
                for key in ('groom', 'source_mesh', 'binding'):
                    self.validate_path(groom.get(key))
                materials = groom.get('materials')
                if isinstance(materials, list):
                    for path in materials:
                        self.validate_path(path)

    def validate_path(self, path):
        if not isinstance(path, str) or not path.startswith('/'):
            return
        segments = path.split('/')[1:]
        root = segments[0].casefold()
        if root in self.plugins:
            raise ValueError(f'{path}: the isolated Lumen preview cannot mount source project plug-in content.')
        if root != 'game':
            return
        if len(segments) < 3:
            raise ValueError(f'{path}: place the source asset under a named Content folder. Root-level /Game packages cannot be mounted.')
        folder = segments[1].casefold()
        if folder not in self.mounted:
            reason = self.blocked.get(folder, self.reason)
            raise ValueError(f'{path}: the source Content folder is unavailable for Lumen preview because {reason}.')


def mount_preview_project():
    host = Path(os.path.abspath(unreal.Paths.project_dir()))
    if not host.name.startswith(HOST_PREFIX):
        return None
    preview = PreviewProjectContent()
    manifest = host / MANIFEST
    if not manifest.is_file():
        return preview
    data = read_json(manifest, 32 * 1024)
    if not isinstance(data, dict) or data.get('schema_version') != 1 or not isinstance(data.get('source_project'), str):
        raise ValueError('Invalid Lumen preview project metadata.')
    sources = [data['source_project']]
    if data.get('dependency_project') is not None:
        if not isinstance(data['dependency_project'], str):
            raise ValueError('Invalid Lumen dependency project path.')
        sources.append(data['dependency_project'])
    for path in dict.fromkeys(sources):
        mount_content_folders(preview, Path(path))
    unreal.log(f'HumanDuck mounted source project Content folders for preview: {sorted(preview.mounted)}')
    return preview


def mount_content_folders(preview, source):
    if not source.is_absolute() or source.suffix.lower() != '.uproject':
        raise ValueError('Expected an absolute source UE project path for Lumen preview.')
    source = Path(os.path.abspath(source))
    content = source.parent / 'Content'
    try:
        for location in (*reversed(source.parents), source, content):
            if has_reparse(location.lstat()):
                preview.reason = f'{location} is a reparse point'
                return
        entries = list(content.iterdir())
    except OSError as error:
        preview.reason = f'the selected project Content cannot be read ({error.strerror})'
        return
    preview.reason = f'it is missing in {content}'
    preview.plugins.update(project_plugins(source.parent / 'Plugins'))
    counts = {}
    for entry in entries:
        key = entry.name.casefold()
        counts[key] = counts.get(key, 0) + 1
    host_content = Path(os.path.abspath(unreal.Paths.project_content_dir()))
    editor = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem)
    world = editor.get_editor_world() if editor is not None else None
    for entry in entries:
        key = entry.name.casefold()
        if key in preview.blocked or key in preview.mounted or not PACKAGE_FOLDER.fullmatch(entry.name):
            continue
        try:
            info = entry.lstat()
            if has_reparse(info):
                preview.blocked[key] = f'{entry} is a reparse point'
                continue
            if not stat.S_ISDIR(info.st_mode):
                continue
            if counts[key] != 1 or (host_content / entry.name).exists():
                preview.blocked[key] = f'{entry.name} conflicts with another Content folder'
                continue
            if reparse := first_reparse(entry):
                preview.blocked[key] = f'{reparse} is a reparse point'
                continue
        except OSError as error:
            preview.blocked[key] = f'{entry} cannot be read ({error.strerror})'
            continue
        root = f'/Game/{entry.name}/'
        unreal.SystemLibrary.execute_console_command(world, f'PackageName.RegisterMountPoint {root} "{entry.as_posix()}/"')
        preview.mounted.add(key)
