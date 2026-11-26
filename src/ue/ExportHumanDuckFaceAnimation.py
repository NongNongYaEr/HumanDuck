"""Sample an AnimSequence's RigLogic float curves in an isolated UE editor."""
import json
import math
import os

import unreal


def additive_base(asset, additive_type):
    if additive_type not in (unreal.AdditiveAnimationType.AAT_LOCAL_SPACE_BASE,
                             unreal.AdditiveAnimationType.AAT_ROTATION_OFFSET_MESH_SPACE):
        raise ValueError("additive")
    skeleton = asset.get_editor_property("skeleton")
    if skeleton is None:
        raise ValueError("additive_base")
    base_type = asset.get_editor_property("ref_pose_type")
    types = unreal.AdditiveBasePoseType
    if base_type == types.ABPT_REF_POSE:
        return None
    if base_type in (types.ABPT_ANIM_FRAME, types.ABPT_LOCAL_ANIM_FRAME):
        if asset.get_editor_property("ref_frame_index") < 0:
            raise ValueError("additive_base")
    if base_type == types.ABPT_LOCAL_ANIM_FRAME:
        return None
    if base_type not in (types.ABPT_ANIM_FRAME, types.ABPT_ANIM_SCALED):
        raise ValueError("additive_base")
    base = asset.get_editor_property("ref_pose_seq")
    if (not isinstance(base, unreal.AnimSequence) or base.get_editor_property("skeleton") != skeleton or
            base.get_editor_property("additive_anim_type") != unreal.AdditiveAnimationType.AAT_NONE):
        raise ValueError("additive_base")
    return base


def riglogic_value(value):
    if not math.isfinite(value):
        raise ValueError("invalid_value")
    return max(0.0, min(1.0, value))


def sample_additive(asset, times, matched):
    pose_api = unreal.AnimPoseExtensions
    options = unreal.AnimPoseEvaluationOptions()
    options.set_editor_property("evaluation_type", unreal.AnimDataEvalType.RAW)
    options.set_editor_property("should_retarget", False)
    options.set_editor_property("evaluate_curves", True)
    options.set_editor_property("retrieve_additive_as_full_pose", True)
    channels = [{"name": target, "values": []} for _, target in matched]
    sources = [str(source).lower() for source, _ in matched]
    for time in times:
        pose = pose_api.get_anim_pose_at_time(asset, time, options)
        if not pose_api.is_valid(pose):
            raise ValueError("invalid_value")
        names = {str(name).lower(): name for name in pose_api.get_curve_names(pose)}
        for source, channel in zip(sources, channels):
            name = names.get(source)
            value = pose_api.get_curve_weight(pose, name) if name is not None else 0.0
            # RigLogic clamps the evaluated absolute input, after the reference pose is applied.
            channel["values"].append(riglogic_value(value))
    return channels


def sample(request):
    if request["content"]:
        content = request["content"].replace("\\", "/").rstrip("/") + "/"
        if any(char in content for char in '\r\n"') or not os.path.isdir(content):
            raise ValueError("invalid_content")
        world = unreal.get_editor_subsystem(unreal.UnrealEditorSubsystem).get_editor_world()
        unreal.SystemLibrary.execute_console_command(world, 'PackageName.RegisterMountPoint /Game/ "' + content + '"')

    asset = unreal.load_asset(request["package"])
    if not isinstance(asset, unreal.AnimSequence):
        raise ValueError("not_sequence")
    additive_type = asset.get_editor_property("additive_anim_type")
    additive = additive_type != unreal.AdditiveAnimationType.AAT_NONE
    base = additive_base(asset, additive_type) if additive else None

    animation = unreal.AnimationLibrary
    duration = animation.get_sequence_length(asset)
    if not math.isfinite(duration) or not 0 < duration <= 30:
        raise ValueError("duration")
    float_tracks = unreal.RawCurveTrackTypes.RCT_FLOAT
    all_curves = {str(curve).lower(): curve for curve in animation.get_animation_curve_names(asset, float_tracks)}
    bone_tracks = {str(bone).lower() for bone in animation.get_animation_track_names(asset)}
    if base is not None:
        for curve in animation.get_animation_curve_names(base, float_tracks):
            all_curves.setdefault(str(curve).lower(), curve)
        bone_tracks.update(str(bone).lower() for bone in animation.get_animation_track_names(base))
    target_curves = {name.lower(): name for name in request["curves"]}
    matched = [(curve, target_curves[name]) for name, curve in all_curves.items() if name in target_curves]
    if not matched:
        raise ValueError("no_curves")

    # Evaluate in UE so source curve tangents and key interpolation are included at each sample.
    rate = 120
    frames = math.ceil(duration * rate) + 1
    if len(matched) * frames > 2000000:
        raise ValueError("sample_limit")
    times = [min(frame / rate, duration) for frame in range(frames)]
    if additive:
        channels = sample_additive(asset, times, matched)
    else:
        channels = [{"name": target, "values": [
            riglogic_value(animation.get_float_value_at_time(asset, source, time)) for time in times
        ]} for source, target in matched]

    return {"success": True, "version": 1, "name": asset.get_name(), "package": request["package"],
            "durationSeconds": duration, "sampleRate": rate, "curves": channels,
            "ignoredCurveCount": len(all_curves) - len(matched),
            "boneTrackCount": len(bone_tracks), "isAdditive": additive}


def main():
    directory = os.path.dirname(__file__)
    with open(os.path.join(directory, "FaceAnimationRequest.json"), encoding="utf-8") as stream:
        request = json.load(stream)
    try:
        result = sample(request)
    except ValueError as error:
        result = {"success": False, "error": str(error)}
    with open(os.path.join(directory, "FaceAnimationResult.json"), "w", encoding="utf-8") as stream:
        json.dump(result, stream, ensure_ascii=False, separators=(",", ":"), allow_nan=False)


main()
