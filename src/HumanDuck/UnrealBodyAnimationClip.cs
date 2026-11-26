using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed class UnrealBodyAnimationClip
{
    private const int SampleRate = 60, TransformBytes = 10 * sizeof(float), MaximumBones = 512;
    private const int ReportLimit = 2 * 1024 * 1024, FrameBytesLimit = 32 * 1024 * 1024;
    private const string ReportFile = "BodyAnimationResult.json", FramesFile = "BodyAnimationFrames.f32";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // MetaHuman body animation reference skeletons use -X for canonical right,
    // Z for up and Y for front. Translation is converted from cm separately.
    private static readonly Matrix4x4 UnrealToCanonical = new(
        -1, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 1);

    private readonly record struct LocalTransform(Vector3 Translation, Quaternion Rotation, Vector3 Scale)
    {
        internal Matrix4x4 Linear => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation);
        internal Matrix4x4 Matrix => Linear with { Translation = Translation };

        internal static LocalTransform Interpolate(LocalTransform a, LocalTransform b, float fraction) => fraction switch
        {
            0 => a,
            1 => b,
            _ => new(Vector3.Lerp(a.Translation, b.Translation, fraction),
                Quaternion.Normalize(Quaternion.Slerp(a.Rotation, b.Rotation, fraction)),
                Vector3.Lerp(a.Scale, b.Scale, fraction))
        };
    }

    private sealed record BoneDescription([property: JsonRequired] string Name, [property: JsonRequired] string? Parent,
        [property: JsonRequired] bool Authored, float[] ReferenceLocal, float[] ReferenceWorld);
    private sealed record Report(bool Success, string? Error, int Version, string Name, string Package, string SourceSkeleton,
        double DurationSeconds, int SampleRate, int FrameCount, int FramesBytes, string FramesSha256, int BoneTrackCount,
        BoneDescription[] Bones, bool IsAdditive = false, string? Retargeter = null);
    private readonly record struct Joint(int Parent, bool Authored, Vector3 SourceReferenceTranslation,
        Matrix4x4 TargetLocal, Matrix4x4 InverseTargetBind, Matrix4x4 SourceParentToTargetParent,
        Matrix4x4 TargetBindInSourceParent);

    private readonly LocalTransform[] frames;
    private readonly Joint[] joints;
    private readonly int[] order;
    private readonly int frameCount;

    internal string Name { get; }
    internal string Package { get; }
    internal double DurationSeconds { get; }
    internal int BoneTrackCount { get; }
    internal bool IsAdditive { get; }
    internal string? Retargeter { get; }
    internal string? RetargeterName => Retargeter is { } package ? package[(package.LastIndexOf('/') + 1)..] : null;

    private UnrealBodyAnimationClip(Report report, byte[] data, WardrobeJoint[] target, CancellationToken token)
    {
        (joints, order) = BindSkeleton(report.Bones, target);
        Name = report.Name;
        Package = report.Package;
        DurationSeconds = report.DurationSeconds;
        BoneTrackCount = report.BoneTrackCount;
        IsAdditive = report.IsAdditive;
        Retargeter = report.Retargeter;
        frameCount = report.FrameCount;
        frames = new LocalTransform[data.Length / TransformBytes];
        Span<float> values = stackalloc float[10];
        for (int i = 0; i < frames.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var bytes = data.AsSpan(i * TransformBytes, TransformBytes);
            for (int j = 0; j < values.Length; j++)
                values[j] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(j * sizeof(float))..]);
            frames[i] = ParseTransform(values);
        }
    }

    internal static async Task<UnrealBodyAnimationClip> ReadFilesAsync(string host, string package, WardrobeJoint[] skeleton,
        CancellationToken token, string? retargeter = null)
    {
        byte[] metadata = await ReadBoundedAsync(Path.Combine(host, ReportFile), ReportLimit, token).ConfigureAwait(false);
        var report = JsonSerializer.Deserialize<Report>(metadata, JsonOptions);
        if (report?.Success != true)
            throw new InvalidDataException(ExportError(report?.Error));
        if (report.Version != 1 || report.Package != package || report.Retargeter != retargeter ||
            string.IsNullOrWhiteSpace(report.Name) || report.Name.Length > 160 ||
            string.IsNullOrWhiteSpace(report.SourceSkeleton) || report.SourceSkeleton.Length > 1024 ||
            !double.IsFinite(report.DurationSeconds) || report.DurationSeconds is <= 0 or > 30 || report.SampleRate != SampleRate ||
            report.Bones is not { Length: > 0 and <= MaximumBones } || report.Bones.Length != skeleton.Length ||
            report.BoneTrackCount <= 0 || report.BoneTrackCount != report.Bones.Count(bone => bone is { Authored: true }) ||
            report.FrameCount != (int)Math.Ceiling(report.DurationSeconds * SampleRate) + 1 ||
            (long)report.Bones.Length * report.FrameCount * TransformBytes != report.FramesBytes ||
            report.FramesBytes > FrameBytesLimit || report.FramesSha256 is not { Length: 64 } || !report.FramesSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("UE 身体动画采样报告无效或与当前骨骼不匹配。");

        byte[] data = await ReadBoundedAsync(Path.Combine(host, FramesFile), report.FramesBytes, token).ConfigureAwait(false);
        if (data.Length != report.FramesBytes || !Convert.ToHexString(SHA256.HashData(data)).Equals(report.FramesSha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("UE 身体动画采样数据的长度或校验值不匹配。");
        return new(report, data, skeleton, token);
    }

    internal static Task<UnrealBodyAnimationClip> ReadRetargetedAsync(string asset, string retargeter, string editor,
        WardrobeJoint[] skeleton, CancellationToken token)
    {
        if (!UnrealIdentityImport.IsEditor(editor))
            throw new InvalidDataException("请选择本机 UE 的 UnrealEditor-Cmd.exe。");
        var source = UnrealAnimationAsset.LocateAsset(asset, editor);
        var mapping = UnrealAnimationAsset.LocateAsset(retargeter, editor);
        if (source.Content is null || !source.Content.Equals(mapping.Content, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择同一个本机 UE 项目 Content 中的动画和 IK Retargeter。");
        return UnrealPreviewBridge.RunAsync(editor, "BodyRetarget", "HumanDuckBodyRetarget", ReportFile, "身体动画重定向",
            new { content = source.Content, package = source.Package, retargeter = mapping.Package, bones = DescribeBones(skeleton) },
            (path, cancel) => ReadFilesAsync(Path.GetDirectoryName(path)!, source.Package, skeleton, cancel, mapping.Package), token);
    }

    internal static object DescribeBones(WardrobeJoint[] skeleton) => skeleton.Select(joint => new
    {
        name = joint.Name, parent = joint.Parent < 0 ? null : skeleton[joint.Parent].Name
    }).ToArray();

    internal Matrix4x4[]? Sample(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds));
        if (seconds > DurationSeconds)
            return null;
        double time = Math.Clamp(seconds, 0, DurationSeconds);
        int first = Math.Min((int)(time * SampleRate), frameCount - 2);
        double start = (double)first / SampleRate;
        double end = Math.Min((double)(first + 1) / SampleRate, DurationSeconds);
        float fraction = (float)Math.Clamp((time - start) / (end - start), 0, 1);
        int firstOffset = first * joints.Length, secondOffset = firstOffset + joints.Length;
        var world = new Matrix4x4[joints.Length];
        var skin = new Matrix4x4[joints.Length];
        foreach (int i in order)
        {
            var joint = joints[i];
            var local = joint.TargetLocal;
            if (joint.Authored)
            {
                var sample = LocalTransform.Interpolate(frames[firstOffset + i], frames[secondOffset + i], fraction);
                var translation = Vector3.TransformNormal((sample.Translation - joint.SourceReferenceTranslation) * .01f,
                    joint.SourceParentToTargetParent);
                local = (joint.TargetBindInSourceParent * sample.Linear * joint.SourceParentToTargetParent) with
                    { Translation = joint.TargetLocal.Translation + translation };
            }
            world[i] = joint.Parent < 0 ? local : local * world[joint.Parent];
            skin[i] = joint.InverseTargetBind * world[i];
            if (!IsAffine(skin[i]) || skin[i].Translation.LengthSquared() > 10_000 ||
                LinearDistance(skin[i], default) > 128 || MathF.Abs(skin[i].GetDeterminant()) < 1e-8f)
                throw new InvalidDataException("UE 身体动画在当前骨骼上产生了超出范围的变形。");
        }
        return skin;
    }

    private static (Joint[] Joints, int[] Order) BindSkeleton(BoneDescription[] source, WardrobeJoint[] target)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceLocal = new LocalTransform[target.Length];
        var sourceWorld = new LocalTransform[target.Length];
        var targetWorld = new Matrix4x4[target.Length];
        var targetOrientation = new Matrix4x4[target.Length];
        int roots = 0;
        for (int i = 0; i < target.Length; i++)
        {
            if (target[i] is not { } bone || source[i] is not { } reference || string.IsNullOrWhiteSpace(bone.Name) ||
                bone.Name.Length > 128 || !names.Add(bone.Name) || !string.Equals(reference.Name, bone.Name, StringComparison.OrdinalIgnoreCase) ||
                bone.Parent < -1 || bone.Parent >= target.Length || bone.Parent == i ||
                !string.Equals(reference.Parent, bone.Parent < 0 ? null : target[bone.Parent]?.Name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("UE 身体动画的骨骼名称或父子层级与当前 DNA 不匹配。");
            if (bone.Parent < 0)
                roots++;
            sourceLocal[i] = ParseTransform(reference.ReferenceLocal);
            sourceWorld[i] = ParseTransform(reference.ReferenceWorld);
            targetWorld[i] = ReadTargetTransform(bone.NeutralWorld);
            if (!Matrix4x4.Decompose(targetWorld[i], out var scale, out var orientation, out _) ||
                scale.X <= 0 || scale.Y <= 0 || scale.Z <= 0)
                throw new InvalidDataException("当前身体 DNA 的参考骨骼基底无效。");
            targetOrientation[i] = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(orientation));
            if (LinearDistance(Matrix4x4.CreateScale(scale) * targetOrientation[i], targetWorld[i]) > .002f)
                throw new InvalidDataException("当前身体 DNA 的参考骨骼基底包含无法对齐的剪切。");
        }
        if (roots != 1)
            throw new InvalidDataException("当前身体骨骼必须包含唯一根关节。");

        var order = new int[target.Length];
        var visited = new byte[target.Length];
        int count = 0;
        for (int i = 0; i < target.Length; i++)
            Visit(i);

        var joints = new Joint[target.Length];
        var witnessedAxes = Vector3.Zero;
        float alignment = 0;
        int witnesses = 0;
        foreach (int i in order)
        {
            int parent = target[i].Parent;
            var local = sourceLocal[i];
            var reconstructed = parent < 0 ? local.Matrix : local.Matrix * sourceWorld[parent].Matrix;
            if (Vector3.Distance(reconstructed.Translation, sourceWorld[i].Translation) > .05f ||
                LinearDistance(reconstructed, sourceWorld[i].Linear) > .002f)
                throw new InvalidDataException("UE 身体动画的局部与世界参考姿势不一致。");

            if (!Matrix4x4.Invert(targetWorld[i], out var inverseTarget) || !Matrix4x4.Invert(local.Linear, out var inverseSourceLocal))
                throw new InvalidDataException("身体动画的参考骨骼变换不可逆。");
            var targetLocal = parent < 0 ? targetWorld[i] : targetWorld[i] * joints[parent].InverseTargetBind;
            var sourceToTarget = UnrealToCanonical;
            if (parent >= 0)
            {
                sourceToTarget = Matrix4x4.CreateFromQuaternion(sourceWorld[parent].Rotation) * UnrealToCanonical *
                    Matrix4x4.Transpose(targetOrientation[parent]);
                var ueEdge = Vector3.TransformNormal((sourceWorld[i].Translation - sourceWorld[parent].Translation) * .01f, UnrealToCanonical);
                var targetEdge = targetWorld[i].Translation - targetWorld[parent].Translation;
                if (ueEdge.LengthSquared() >= .0001f && targetEdge.LengthSquared() >= .0001f)
                {
                    var direction = Vector3.Normalize(ueEdge);
                    float agreement = Vector3.Dot(direction, Vector3.Normalize(targetEdge));
                    if (agreement < .75f)
                        throw new InvalidDataException("UE 身体动画的参考骨骼方向与当前 DNA 不兼容。");
                    witnessedAxes += direction * direction;
                    alignment += agreement;
                    witnesses++;
                }
            }

            // Transform the source's bind-relative linear delta into the target
            // parent frame. Apply translations separately so rotation cannot move
            // the target's neutral joint pivots or replace its limb lengths.
            var targetInSource = (targetLocal with { Translation = Vector3.Zero }) * Matrix4x4.Transpose(sourceToTarget) * inverseSourceLocal;
            joints[i] = new(parent, source[i].Authored, local.Translation, targetLocal, inverseTarget, sourceToTarget, targetInSource);
        }
        if (witnesses < 8 || alignment < witnesses * .96f ||
            Math.Min(witnessedAxes.X, Math.Min(witnessedAxes.Y, witnessedAxes.Z)) < witnesses * .05f)
            throw new InvalidDataException("无法从参考骨骼确认 UE 身体动画的坐标基底。");
        return (joints, order);

        void Visit(int index)
        {
            if (visited[index] == 2)
                return;
            if (visited[index] == 1)
                throw new InvalidDataException("当前身体骨骼存在循环父级。");
            visited[index] = 1;
            if (target[index].Parent >= 0)
                Visit(target[index].Parent);
            visited[index] = 2;
            order[count++] = index;
        }
    }

    private static LocalTransform ParseTransform(ReadOnlySpan<float> values)
    {
        if (values.Length != 10)
            throw new InvalidDataException("UE 身体动画缺少完整的局部变换。");
        var position = new Vector3(values[0], values[1], values[2]);
        var rotation = new Quaternion(values[3], values[4], values[5], values[6]);
        var scale = new Vector3(values[7], values[8], values[9]);
        float length = rotation.LengthSquared();
        if (!InRange(position, -10_000, 10_000) || !InRange(scale, .05f, 20) ||
            !float.IsFinite(length) || length is < .9801f or > 1.0201f)
            throw new InvalidDataException("UE 身体动画包含无效的平移、旋转或缩放。");
        return new(position, Quaternion.Normalize(rotation), scale);
    }

    private static Matrix4x4 ReadTargetTransform(float[] values)
    {
        if (values is not { Length: 16 })
            throw new InvalidDataException("当前身体 DNA 缺少完整的参考骨骼变换。");
        var m = new Matrix4x4(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7],
            values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15]);
        if (!IsAffine(m) || m.Translation.LengthSquared() > 100 || LinearDistance(m, default) > 20)
            throw new InvalidDataException("当前身体 DNA 的参考骨骼变换无效。");
        return m;
    }

    private static bool IsAffine(Matrix4x4 m) => MathF.Abs(m.M14) <= 1e-5f && MathF.Abs(m.M24) <= 1e-5f &&
        MathF.Abs(m.M34) <= 1e-5f && MathF.Abs(m.M44 - 1) <= 1e-5f &&
        float.IsFinite(m.Translation.LengthSquared()) && float.IsFinite(LinearDistance(m, default));

    private static float LinearDistance(Matrix4x4 a, Matrix4x4 b)
    {
        var diff = a - b;
        return MathF.Max(new Vector3(diff.M11, diff.M12, diff.M13).Length(),
            MathF.Max(new Vector3(diff.M21, diff.M22, diff.M23).Length(), new Vector3(diff.M31, diff.M32, diff.M33).Length()));
    }

    private static bool InRange(Vector3 value, float min, float max) =>
        value.X >= min && value.X <= max && value.Y >= min && value.Y <= max && value.Z >= min && value.Z <= max;

    private static async Task<byte[]> ReadBoundedAsync(string path, int maximum, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length < 1 || stream.Length > maximum)
            throw new InvalidDataException("UE 身体动画采样文件的大小超出范围。");
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1)
            throw new InvalidDataException("UE 身体动画采样文件的长度发生变化。");
        return data;
    }

    private static string ExportError(string? code) => code switch
    {
        "invalid_content" => "无法只读挂载源 UE 项目的 Content 目录。",
        "not_sequence" => "所选资产无法加载为 UE AnimSequence。",
        "additive" => "所选身体动画的叠加模式暂不支持。",
        "additive_base" => "无法读取叠加动画的基准姿势。请检查基准帧，或在同一 UE 项目中提供使用相同骨架的普通基准动画。",
        "incompatible_skeleton" => "UE 动画的参考骨骼与当前 MetaHuman 身体骨骼不兼容。",
        "retargeter" => "所选资产无法加载为 UE IK Retargeter。",
        "retarget_source" => "IK Retargeter 的源骨架与动画不匹配。",
        "retarget_target" => "IK Retargeter 的目标骨骼名称或父级与当前身体 DNA 不匹配。",
        "retarget_mapping" => "IK Retargeter 缺少对应当前动作的有效骨骼链映射。",
        "retarget_evaluation" => "UE 无法按时间求值此重定向配置。",
        "no_tracks" => "此 AnimSequence 没有可读的身体骨骼轨道。",
        "duration" => "UE 身体动画预览支持大于 0 秒、最长 30 秒的片段。",
        "sample_limit" => "此身体动画的采样数据过大。请截取较短的片段。",
        "invalid_value" => "UE 返回了无法读取的身体骨骼变换。",
        _ => "UE 未能采样所选身体动画。"
    };
}
