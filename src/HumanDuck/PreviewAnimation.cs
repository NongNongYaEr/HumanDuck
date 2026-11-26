using System.Numerics;

namespace HumanDuck;

internal enum PreviewAnimationScope { Face, Body, Combined }

internal readonly record struct PreviewAnimationFrame(float[] Controls, BodyPose Body, bool RawFace = false,
    Matrix4x4[]? BodyPalette = null);

internal readonly record struct PreviewAnimationTracks(PreviewAnimationClip? Face, PreviewAnimationClip? Body)
{
    internal double DurationSeconds => Body?.DurationSeconds ?? Face?.DurationSeconds ?? 0;

    internal static PreviewAnimationTracks FromClip(PreviewAnimationClip clip) => new(
        clip.Scope == PreviewAnimationScope.Body ? null : clip,
        clip.Scope == PreviewAnimationScope.Face ? null : clip);
}

internal sealed class PreviewAnimationTrackSampler
{
    private readonly float[] neutral;
    private readonly PreviewAnimationSampler? face, body;
    private readonly UnrealFaceAnimation? rawFace;
    private readonly UnrealBodyAnimationClip? unrealBody;
    internal bool HasMotion => rawFace is not null || unrealBody is not null || body is not null || face?.HasFaceMotion == true;
    internal int MissingFaceControls => face?.MissingControls.Count ?? 0;

    internal PreviewAnimationTrackSampler(DnaDocument head, PreviewAnimationTracks tracks)
    {
        neutral = head.NeutralControls();
        rawFace = tracks.Face?.Unreal;
        unrealBody = tracks.Body?.UnrealBody;
        face = rawFace is null ? tracks.Face?.Bind(head) : null;
        body = unrealBody is not null ? null : tracks.Body == tracks.Face ? face : tracks.Body?.Bind(head);
    }

    internal PreviewAnimationFrame Sample(double seconds)
    {
        var faceFrame = face?.Sample(seconds);
        var bodyPose = body == face ? faceFrame?.Body : body?.Sample(seconds).Body;
        var controls = rawFace?.Sample(seconds) ?? faceFrame?.Controls ?? neutral;
        return new(controls, bodyPose ?? default, rawFace is not null, unrealBody?.Sample(seconds));
    }
}

internal sealed class PreviewAnimationClip
{
    internal readonly record struct Channel(string Name, float Strength);
    internal readonly record struct Key(double Seconds, BodyPose Body, Channel[] Channels);

    private readonly Key[] keys = [];
    internal string Id { get; }
    internal string Name { get; }
    internal string Description { get; }
    internal PreviewAnimationScope Scope { get; }
    internal UnrealFaceAnimation? Unreal { get; }
    internal UnrealBodyAnimationClip? UnrealBody { get; }
    internal double DurationSeconds => Unreal?.DurationSeconds ?? UnrealBody?.DurationSeconds ?? keys[^1].Seconds;

    internal PreviewAnimationClip(UnrealFaceAnimation animation)
    {
        Id = "ue-face-" + Guid.NewGuid().ToString("N");
        Name = "UE · " + animation.Name;
        Description = animation.IsAdditive ? "AnimSequence 面部叠加曲线 · 已合成基准姿势" : "AnimSequence 面部原始曲线";
        Scope = PreviewAnimationScope.Face;
        Unreal = animation;
    }

    internal PreviewAnimationClip(UnrealBodyAnimationClip animation)
    {
        Id = "ue-body-" + Guid.NewGuid().ToString("N");
        Name = "UE · " + animation.Name;
        if (animation.RetargeterName is { } mapping)
            Name += " → " + mapping;
        Description = animation.Retargeter is not null ? "AnimSequence 身体骨骼轨道 · 已通过 UE IK 重定向" : "AnimSequence 身体骨骼轨道";
        Scope = PreviewAnimationScope.Body;
        UnrealBody = animation;
    }

    internal PreviewAnimationClip(string id, string name, string description, PreviewAnimationScope scope, Key[] keys)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || keys.Length < 2 ||
            keys[0].Seconds != 0 || keys[0].Body != default || keys[^1].Body != default ||
            keys[0].Channels.Length != 0 || keys[^1].Channels.Length != 0)
            throw new InvalidDataException("预览动画需要有效名称和中性的起止关键帧。");
        for (int i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            if (!double.IsFinite(key.Seconds) || key.Seconds > 30 || (i > 0 && key.Seconds <= keys[i - 1].Seconds) ||
                !key.Body.IsSupported() || key.Channels.Any(channel => string.IsNullOrWhiteSpace(channel.Name) ||
                    !float.IsFinite(channel.Strength) || channel.Strength is < -1 or > 1) ||
                key.Channels.Select(channel => channel.Name).Distinct(StringComparer.Ordinal).Count() != key.Channels.Length)
                throw new InvalidDataException($"预览动画「{name}」包含无效关键帧。");
        }
        bool face = keys.Any(key => key.Channels.Length > 0);
        bool body = keys.Any(key => key.Body != default);
        if (face != (scope != PreviewAnimationScope.Body) || body != (scope != PreviewAnimationScope.Face))
            throw new InvalidDataException($"预览动画「{name}」的轨道与类别不一致。");
        Id = id;
        Name = name;
        Description = description;
        Scope = scope;
        this.keys = keys.Select(key => key with { Channels = (Channel[])key.Channels.Clone() }).ToArray();
    }

    internal PreviewAnimationSampler Bind(DnaDocument head)
    {
        var controls = head.Metadata.Controls;
        var neutral = head.NeutralControls();
        var needed = keys.SelectMany(key => key.Channels).Select(channel => channel.Name).Distinct(StringComparer.Ordinal);
        var mapping = new Dictionary<string, int>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (string name in needed)
        {
            int index = Array.FindIndex(controls, control => control.Name == name && control.Minimum < control.Maximum);
            if (index >= 0)
                mapping.Add(name, index);
            else
                missing.Add(name);
        }

        var frames = new PreviewAnimationSampler.Frame[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            var key = keys[i];
            var values = (float[])neutral.Clone();
            foreach (var channel in key.Channels)
            {
                if (!mapping.TryGetValue(channel.Name, out int index))
                    continue;
                var range = controls[index];
                float start = Math.Clamp(neutral[index], range.Minimum, range.Maximum);
                float end = channel.Strength < 0 ? range.Minimum : range.Maximum;
                values[index] = start + (end - start) * Math.Abs(channel.Strength);
            }
            frames[i] = new(key.Seconds, values, key.Body);
        }
        bool hasFaceMotion = frames.Any(frame => !frame.Controls.AsSpan().SequenceEqual(neutral));
        return new(frames, hasFaceMotion, missing.ToArray());
    }
}

internal sealed class PreviewAnimationSampler
{
    internal readonly record struct Frame(double Seconds, float[] Controls, BodyPose Body);
    private readonly Frame[] frames;
    internal bool HasFaceMotion { get; }
    internal IReadOnlyList<string> MissingControls { get; }
    internal double DurationSeconds => frames[^1].Seconds;

    internal PreviewAnimationSampler(Frame[] frames, bool hasFaceMotion, string[] missingControls)
    {
        this.frames = frames;
        HasFaceMotion = hasFaceMotion;
        MissingControls = Array.AsReadOnly(missingControls);
    }

    internal PreviewAnimationFrame Sample(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds), "预览时间必须为有限数值。");
        if (seconds <= 0 || seconds >= DurationSeconds)
            return new((float[])frames[0].Controls.Clone(), frames[0].Body);

        int next = 1;
        while (frames[next].Seconds < seconds)
            next++;
        var first = frames[next - 1];
        var second = frames[next];
        float t = (float)((seconds - first.Seconds) / (second.Seconds - first.Seconds));
        t = t * t * (3 - 2 * t);
        var values = new float[first.Controls.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = Mix(first.Controls[i], second.Controls[i], t);
        var a = first.Body;
        var b = second.Body;
        // Native pose evaluation supports fractional degrees. The manual panel
        // and library pose validation still use their existing integer values.
        return new(values, new(
            Mix(a.LeftArm, b.LeftArm, t), Mix(a.RightArm, b.RightArm, t),
            Mix(a.LeftElbow, b.LeftElbow, t), Mix(a.RightElbow, b.RightElbow, t),
            Mix(a.LeftKnee, b.LeftKnee, t), Mix(a.RightKnee, b.RightKnee, t),
            Mix(a.HeadTurn, b.HeadTurn, t)));
    }

    private static float Mix(float a, float b, float amount) => a + (b - a) * amount;
}

internal static class PreviewAnimation
{
    internal static IReadOnlyList<PreviewAnimationClip> Clips { get; } = Array.AsReadOnly<PreviewAnimationClip>(
    [
        new("face-expressions", "面部表情巡检", "依次检查双眼闭合、微笑、下颌张开和单侧嘴角。", PreviewAnimationScope.Face,
        [
            Key(0), Key(.65), Key(.75, face: Face(blink: 1)), Key(.82, face: Face(blink: 1)), Key(.99),
            Key(1.49), Key(2.09, face: Face(smileLeft: .84f, smileRight: .84f, cheek: .21f)),
            Key(2.76, face: Face(smileLeft: .84f, smileRight: .84f, cheek: .21f)), Key(3.32),
            Key(3.75), Key(4.31, face: Face(jaw: .81f, brow: .21f)), Key(4.98, face: Face(jaw: .81f, brow: .21f)),
            Key(5.54), Key(5.90), Key(6.43, face: Face(smileLeft: .78f, smileRight: .15f)),
            Key(7.04, face: Face(smileLeft: .78f, smileRight: .15f)), Key(7.67), Key(8.20)
        ]),
        new("face-gaze", "视线与眨眼", "检查左右和上下视线、眼睑及眉部细节。", PreviewAnimationScope.Face,
        [
            Key(0), Key(.52), Key(1.09, face: Face(lookX: -.67f)), Key(1.66, face: Face(lookX: -.67f)),
            Key(1.75, face: Face(blink: 1, lookX: -.67f)), Key(1.83, face: Face(blink: 1, lookX: .59f)),
            Key(2.01, face: Face(lookX: .59f)), Key(2.62, face: Face(lookX: .59f)),
            Key(3.20, face: Face(lookY: .55f, brow: .31f)), Key(3.73, face: Face(lookY: .55f, brow: .31f)),
            Key(4.30, face: Face(lookY: -.43f)), Key(4.82, face: Face(lookY: -.43f)), Key(5.50), Key(6.0)
        ]),
        new("body-joints", "肩肘膝关节巡检", "连续抬臂、屈肘和屈膝，检查蒙皮及服饰随动。", PreviewAnimationScope.Body,
        [
            Key(0), Key(.60), Key(1.50, Pose(leftArm: 48, rightArm: 43)), Key(2.12, Pose(leftArm: 48, rightArm: 43)),
            Key(3.03, Pose(leftArm: 48, rightArm: 43, leftElbow: 76, rightElbow: 68)),
            Key(3.65, Pose(leftArm: 48, rightArm: 43, leftElbow: 76, rightElbow: 68)), Key(4.51),
            Key(5.43, Pose(leftKnee: 61, rightKnee: 47)), Key(6.08, Pose(leftKnee: 61, rightKnee: 47)),
            Key(6.98), Key(7.55)
        ]),
        new("body-alternating", "左右肢体交替", "左右臂和膝盖交替活动，连同头颈一起检查。", PreviewAnimationScope.Body,
        [
            Key(0), Key(.60), Key(1.51, Pose(leftArm: 47, leftElbow: 66, leftKnee: 34, turn: -26)),
            Key(2.14, Pose(leftArm: 47, leftElbow: 66, leftKnee: 34, turn: -26)),
            Key(3.17, Pose(rightArm: 48, rightElbow: 65, rightKnee: 39, turn: 29)),
            Key(3.79, Pose(rightArm: 48, rightElbow: 65, rightKnee: 39, turn: 29)),
            Key(4.72, Pose(leftArm: 22, rightArm: 20, leftElbow: 27, rightElbow: 31)),
            Key(5.41), Key(6.0)
        ]),
        new("combined-review", "整人联动巡检", "把转头、眨眼、微笑和张嘴与四肢动作放到同一条时间轴。", PreviewAnimationScope.Combined,
        [
            Key(0), Key(.62), Key(1.48, Pose(leftArm: 17, turn: -32), Face(lookX: -.24f)),
            Key(1.72, Pose(leftArm: 17, turn: -32), Face(lookX: -.24f)),
            Key(1.82, Pose(leftArm: 17, turn: -32), Face(blink: 1, lookX: -.24f)),
            Key(1.90, Pose(leftArm: 17, turn: -32), Face(blink: 1)),
            Key(2.10, Pose(leftArm: 17, turn: -28)),
            Key(2.83, Pose(leftArm: 35, rightArm: 32, leftElbow: 27, rightElbow: 23),
                Face(smileLeft: .80f, smileRight: .80f, cheek: .18f)),
            Key(3.29, Pose(leftArm: 35, rightArm: 32, leftElbow: 27, rightElbow: 23),
                Face(smileLeft: .80f, smileRight: .80f, cheek: .18f)),
            Key(4.23, Pose(leftArm: 29, rightArm: 41, leftElbow: 44, rightElbow: 64, turn: 33), Face(jaw: .77f)),
            Key(4.93, Pose(leftArm: 29, rightArm: 41, leftElbow: 44, rightElbow: 64, turn: 33), Face(jaw: .77f)),
            Key(5.75, Pose(rightArm: 23, rightElbow: 31, leftKnee: 49, rightKnee: 38, turn: 18),
                Face(smileLeft: .61f, smileRight: .53f)),
            Key(6.34, Pose(rightArm: 23, rightElbow: 31, leftKnee: 49, rightKnee: 38, turn: 18),
                Face(smileLeft: .61f, smileRight: .53f)),
            Key(7.32), Key(8.0)
        ])
    ]);

    internal static PreviewAnimationClip Default => Clips[^1];

    internal static PreviewAnimationClip? Find(string? id) =>
        Clips.FirstOrDefault(clip => string.Equals(clip.Id, id, StringComparison.Ordinal));

    private static PreviewAnimationClip.Key Key(double seconds, BodyPose body = default,
        PreviewAnimationClip.Channel[]? face = null) => new(seconds, body, face ?? []);

    private static BodyPose Pose(float leftArm = 0, float rightArm = 0, float leftElbow = 0, float rightElbow = 0,
        float leftKnee = 0, float rightKnee = 0, float turn = 0) =>
        new(leftArm, rightArm, leftElbow, rightElbow, leftKnee, rightKnee, turn);

    private static PreviewAnimationClip.Channel[] Face(float blink = 0, float jaw = 0, float smileLeft = 0,
        float smileRight = 0, float cheek = 0, float brow = 0, float lookX = 0, float lookY = 0)
    {
        PreviewAnimationClip.Channel[] channels =
        [
            new("CTRL_L_eye_blink.ty", blink), new("CTRL_R_eye_blink.ty", blink), new("CTRL_C_jaw.ty", jaw),
            new("CTRL_L_mouth_cornerPull.ty", smileLeft), new("CTRL_R_mouth_cornerPull.ty", smileRight),
            new("CTRL_L_eye_cheekRaise.ty", cheek), new("CTRL_R_eye_cheekRaise.ty", cheek),
            new("CTRL_L_brow_raiseIn.ty", brow), new("CTRL_R_brow_raiseIn.ty", brow),
            // The face board's center eye control is a UI alias for this pair.
            new("CTRL_L_eye.tx", lookX), new("CTRL_R_eye.tx", lookX),
            new("CTRL_L_eye.ty", lookY), new("CTRL_R_eye.ty", lookY)
        ];
        return channels.Where(channel => channel.Strength != 0).ToArray();
    }
}
