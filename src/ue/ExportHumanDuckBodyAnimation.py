"""Read local AnimSequence bone transforms in an isolated UE commandlet."""
import hashlib
import json
import math
import os
import struct

import unreal


SAMPLE_RATE = 60
MAXIMUM_BONES = 512
MAXIMUM_FRAME_BYTES = 32 * 1024 * 1024
TRANSFORM = struct.Struct("<10f")


def read_request(request):
    if not isinstance(request, dict):
        raise ValueError("invalid_request")
    package = request.get("package")
    content = request.get("content")
    bones = request.get("bones")
    mount = "/Game/" if content else "/MetaHumanCharacter/"
    if (not isinstance(package, str) or not package.startswith(mount) or len(package) > 1024 or
            any(char in package for char in '\\"\r\n') or
            any(not part or part in (".", "..") for part in package[1:].split("/")) or
            not isinstance(bones, list) or not 1 <= len(bones) <= MAXIMUM_BONES):
        raise ValueError("invalid_request")
    names = set()
    roots = 0
    for bone in bones:
        if not isinstance(bone, dict) or set(bone) != {"name", "parent"}:
            raise ValueError("invalid_request")
        name, parent = bone["name"], bone["parent"]
        if (not isinstance(name, str) or not 1 <= len(name) <= 128 or not name.strip() or
                parent is not None and (not isinstance(parent, str) or not 1 <= len(parent) <= 128) or
                name.casefold() in names or parent is not None and parent.casefold() == name.casefold()):
            raise ValueError("invalid_request")
        names.add(name.casefold())
        roots += parent is None
    if roots != 1 or any(bone["parent"] is not None and bone["parent"].casefold() not in names for bone in bones):
        raise ValueError("invalid_request")
    if content is not None:
        if not isinstance(content, str) or not content or any(char in content for char in '\r\n"') or not os.path.isdir(content):
            raise ValueError("invalid_content")
        folder = content.replace("\\", "/").rstrip("/") + "/"
        world = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_editor_world()
        unreal.SystemLibrary.execute_console_command(world, 'PackageName.RegisterMountPoint /Game/ "' + folder + '"')
    return package, bones, names


def pack_transform(transform):
    translation, rotation, scale = transform.translation, transform.rotation, transform.scale3d
    position = [translation.x, translation.y, translation.z]
    quaternion = [rotation.x, rotation.y, rotation.z, rotation.w]
    scaling = [scale.x, scale.y, scale.z]
    if (not all(math.isfinite(value) and abs(value) <= 10000 for value in position) or
            not all(math.isfinite(value) for value in quaternion) or
            not all(math.isfinite(value) and 0.05 <= value <= 20 for value in scaling)):
        raise ValueError("invalid_value")
    length = math.hypot(*quaternion)
    if not 0.99 <= length <= 1.01:
        raise ValueError("invalid_value")
    return [*position, *(value / length for value in quaternion), *scaling]


def animation_tracks(asset):
    return {str(name).casefold() for name in unreal.AnimationLibrary.get_animation_track_names(asset)}


def additive_base(asset, skeleton, additive_type):
    if additive_type not in (unreal.AdditiveAnimationType.AAT_LOCAL_SPACE_BASE,
                             unreal.AdditiveAnimationType.AAT_ROTATION_OFFSET_MESH_SPACE):
        raise ValueError("additive")
    base_type = asset.get_editor_property("ref_pose_type")
    types = unreal.AdditiveBasePoseType
    if base_type == types.ABPT_REF_POSE:
        return None
    if base_type in (types.ABPT_ANIM_FRAME, types.ABPT_LOCAL_ANIM_FRAME):
        if asset.get_editor_property("ref_frame_index") < 0:
            raise ValueError("additive_base")
    if base_type == types.ABPT_LOCAL_ANIM_FRAME:
        return None
    if base_type not in (types.ABPT_ANIM_SCALED, types.ABPT_ANIM_FRAME):
        raise ValueError("additive_base")
    base = asset.get_editor_property("ref_pose_seq")
    if (not isinstance(base, unreal.AnimSequence) or base.get_editor_property("skeleton") != skeleton or
            base.get_editor_property("additive_anim_type") != unreal.AdditiveAnimationType.AAT_NONE):
        raise ValueError("additive_base")
    return base


def sample(request, frames_path):
    package, bones, target_names = read_request(request)
    asset = unreal.load_asset(package)
    if not isinstance(asset, unreal.AnimSequence):
        raise ValueError("not_sequence")
    skeleton = asset.get_editor_property("skeleton")
    if skeleton is None:
        raise ValueError("incompatible_skeleton")

    animation = unreal.AnimationLibrary
    duration = animation.get_sequence_length(asset)
    if not math.isfinite(duration) or not 0 < duration <= 30:
        raise ValueError("duration")
    additive_type = asset.get_editor_property("additive_anim_type")
    additive = additive_type != unreal.AdditiveAnimationType.AAT_NONE
    base = additive_base(asset, skeleton, additive_type) if additive else None
    authored = animation_tracks(asset)
    if base is not None:
        # Preserve any joints contributed by the selected base animation.
        authored.update(animation_tracks(base))
    if not authored:
        raise ValueError("no_tracks")
    if not authored <= target_names:
        raise ValueError("incompatible_skeleton")
    frames = math.ceil(duration * SAMPLE_RATE) + 1
    row_bytes = len(bones) * TRANSFORM.size
    if frames * row_bytes > MAXIMUM_FRAME_BYTES:
        raise ValueError("sample_limit")

    pose_api = unreal.AnimPoseExtensions
    options = unreal.AnimPoseEvaluationOptions()
    options.set_editor_property("evaluation_type", unreal.AnimDataEvalType.RAW)
    options.set_editor_property("should_retarget", False)
    options.set_editor_property("extract_root_motion", False)
    options.set_editor_property("incorporate_root_motion_into_pose", True)
    options.set_editor_property("evaluate_curves", False)
    if additive:
        options.set_editor_property("retrieve_additive_as_full_pose", True)
    local_space = unreal.AnimPoseSpaces.LOCAL
    world_space = unreal.AnimPoseSpaces.WORLD
    first = pose_api.get_anim_pose_at_time(asset, 0.0, options)
    pose_names = {str(name).casefold() for name in pose_api.get_bone_names(first)}
    if not target_names <= pose_names:
        raise ValueError("incompatible_skeleton")
    metadata = []
    for bone in bones:
        name, parent = bone["name"], bone["parent"]
        path = [str(part).casefold() for part in animation.find_bone_path_to_root(asset, name)]
        source_parent = path[1] if len(path) > 1 else None
        if not path or path[0] != name.casefold() or source_parent != (parent.casefold() if parent else None):
            raise ValueError("incompatible_skeleton")
        metadata.append({"name": name, "parent": parent, "authored": name.casefold() in authored,
                         "referenceLocal": pack_transform(pose_api.get_ref_bone_pose(first, name, local_space)),
                         "referenceWorld": pack_transform(pose_api.get_ref_bone_pose(first, name, world_space))})

    row = bytearray(row_bytes)
    digest = hashlib.sha256()
    with open(frames_path, "wb") as stream:
        for frame in range(frames):
            seconds = min(frame / SAMPLE_RATE, duration)
            pose = first if frame == 0 else pose_api.get_anim_pose_at_time(asset, seconds, options)
            for index, bone in enumerate(metadata):
                values = pack_transform(pose_api.get_bone_pose(pose, bone["name"], local_space))
                TRANSFORM.pack_into(row, index * TRANSFORM.size, *values)
            stream.write(row)
            digest.update(row)
    return {"success": True, "version": 1, "name": asset.get_name(), "package": package,
            "sourceSkeleton": skeleton.get_path_name(), "durationSeconds": duration, "sampleRate": SAMPLE_RATE,
            "frameCount": frames, "framesBytes": frames * row_bytes, "framesSha256": digest.hexdigest(),
            "boneTrackCount": len(authored), "bones": metadata, "isAdditive": additive}


def main():
    directory = os.path.dirname(__file__)
    frames = os.path.join(directory, "BodyAnimationFrames.f32")
    temporary = frames + ".part"
    with open(os.path.join(directory, "BodyAnimationRequest.json"), encoding="utf-8") as stream:
        request = json.load(stream)
    try:
        result = sample(request, temporary)
        os.replace(temporary, frames)
    except ValueError as error:
        result = {"success": False, "error": str(error)}
    finally:
        if os.path.exists(temporary):
            os.remove(temporary)
    with open(os.path.join(directory, "BodyAnimationResult.json"), "w", encoding="utf-8") as stream:
        json.dump(result, stream, ensure_ascii=False, separators=(",", ":"), allow_nan=False)


main()
