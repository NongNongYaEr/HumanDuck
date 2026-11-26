using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record FaceTrackingCurve(string Name, Vector2[] Points);

internal static class FaceTrackingLayout
{
    internal sealed record Curve(string Name, string Label, string Region, int First, int Last, int Tail,
        string Start, string End)
    {
        internal int Count => Math.Abs(Last - First) + (Tail < 0 ? 1 : 2);

        internal FaceTrackingCurve Read(JsonElement regions)
        {
            var points = regions.GetProperty(Region);
            int step = First < Last ? 1 : -1;
            var coordinates = new Vector2[Count];
            for (int i = 0; i < coordinates.Length; i++)
            {
                int index = Tail >= 0 && i == coordinates.Length - 1 ? Tail : First + step * i;
                var pixel = points[index];
                coordinates[i] = new(pixel[0].GetSingle(), pixel[1].GetSingle());
            }
            return new(Name, coordinates);
        }
    }

    // The installed Creator neutral fit starts with the eyelid, lip and nasolabial curves.
    internal static readonly Curve[] Curves =
    [
        new("crv_eyelid_upper_r", "右上眼睑", "eyes", 19, 0, -1, "pt_eye_corner_inner_r", "pt_eye_corner_outer_r"),
        new("crv_eyelid_lower_r", "右下眼睑", "eyes", 19, 37, 0, "pt_eye_corner_inner_r", "pt_eye_corner_outer_r"),
        new("crv_eyelid_upper_l", "左上眼睑", "eyes", 83, 64, -1, "pt_eye_corner_inner_l", "pt_eye_corner_outer_l"),
        new("crv_eyelid_lower_l", "左下眼睑", "eyes", 83, 101, 64, "pt_eye_corner_inner_l", "pt_eye_corner_outer_l"),
        new("crv_lip_upper_outer_r", "右上唇外缘", "lips", 24, 0, -1, "pt_lip_philtrum_r", "pt_mouth_corner_r"),
        new("crv_lip_philtrum_r", "右唇峰", "lips", 31, 24, -1, "pt_lip_upper_outer_m", "pt_lip_philtrum_r"),
        new("crv_lip_philtrum_l", "左唇峰", "lips", 31, 38, -1, "pt_lip_upper_outer_m", "pt_lip_philtrum_l"),
        new("crv_lip_upper_outer_l", "左上唇外缘", "lips", 38, 62, -1, "pt_lip_philtrum_l", "pt_mouth_corner_l"),
        new("crv_lip_lower_outer_l", "左下唇外缘", "lips", 90, 62, -1, "pt_lip_lower_outer_m", "pt_mouth_corner_l"),
        new("crv_lip_lower_outer_r", "右下唇外缘", "lips", 90, 117, 0, "pt_lip_lower_outer_m", "pt_mouth_corner_r"),
        new("crv_lip_upper_inner_r", "右上唇内缘", "lips", 142, 118, 0, "pt_lip_upper_inner_m", "pt_mouth_corner_r"),
        new("crv_lip_upper_inner_l", "左上唇内缘", "lips", 142, 166, 62, "pt_lip_upper_inner_m", "pt_mouth_corner_l"),
        new("crv_lip_lower_inner_l", "左下唇内缘", "lips", 191, 167, 62, "pt_lip_lower_inner_m", "pt_mouth_corner_l"),
        new("crv_lip_lower_inner_r", "右下唇内缘", "lips", 191, 215, 0, "pt_lip_lower_inner_m", "pt_mouth_corner_r"),
        new("crv_nasolabial_r", "右鼻唇沟", "nasolabialNose", 0, 24, -1, "pt_naso_upper_r", "pt_naso_lower_r"),
        new("crv_nasolabial_l", "左鼻唇沟", "nasolabialNose", 25, 49, -1, "pt_naso_upper_l", "pt_naso_lower_l")
    ];
}

internal readonly record struct FaceTrackingFrame(Vector3 Target, float Radius, float Distance, float Yaw,
    float Pitch, float HorizontalFov)
{
    internal const int Edge = 720;
    internal static Size ImageSize => new(Edge, Edge);
    internal Camera Camera => new(Target, Radius, Distance, Yaw, Pitch,
        CameraLens.FromHorizontalFov(HorizontalFov), MirrorX: false);

    internal bool IsValid => Target.LengthSquared() < 10_000 && Radius is > .001f and < 10 &&
        Distance is > .001f and < 25 && MathF.Abs(Yaw) <= MathF.PI * 2 &&
        MathF.Abs(Pitch) < MathF.PI / 2 && HorizontalFov is >= 20 and <= 110;

    internal static bool InImage(Vector2 point) => point.X is >= 0 and < Edge && point.Y is >= 0 and < Edge;
}

internal readonly record struct FaceTrackingStyle(int CurveRgb, int PointRgb, int PointSize)
{
    internal static FaceTrackingStyle Default => new(0x00ff00, 0xffff00, 4);
    internal bool IsValid => CurveRgb is >= 0 and <= 0xffffff && PointRgb is >= 0 and <= 0xffffff &&
        PointSize is >= 2 and <= 18;
}

internal sealed record FaceTrackingArchive(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] FaceTrackingFrame Frame,
    [property: JsonRequired] byte[] Picture,
    [property: JsonRequired] FaceTrackingCurve[] Curves,
    [property: JsonRequired] ContourDraft.Snapshot? Edits,
    [property: JsonRequired] FaceTrackingStyle Style,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ContourDraft.Snapshot? AppliedEdits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AutomaticHeadSolved = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CreatorCustomHead = false)
{
    internal const int SizeLimit = 4 * 1024 * 1024;
    private const int PictureLimit = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true, MaxDepth = 24 };

    internal byte[] Encode(string sourceSha256)
    {
        Validate(sourceSha256);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        if (bytes.Length > SizeLimit)
            throw new InvalidDataException("面部追踪草稿超过大小限制。");
        return bytes;
    }

    internal static FaceTrackingArchive Decode(byte[] bytes, string sourceSha256)
    {
        if (bytes.Length is < 2 or > SizeLimit)
            throw new InvalidDataException("面部追踪草稿长度无效。");
        var archive = JsonSerializer.Deserialize<FaceTrackingArchive>(bytes, Json) ??
            throw new InvalidDataException("面部追踪草稿为空。");
        archive.Validate(sourceSha256);
        using var picture = archive.OpenPicture();
        return archive;
    }

    internal ContourDraft CreateDraft(bool applied = false)
    {
        var draft = new ContourDraft(Curves);
        if ((applied ? AppliedEdits : Edits) is { } edits)
            draft.Restore(edits);
        return draft;
    }

    internal bool HasPendingChanges(ContourDraft draft)
    {
        var applied = CreateDraft(applied: true);
        return draft.Curves.Zip(applied.Curves).Any(pair => pair.First.Visible &&
            ContourDraft.HasGeometryChange(pair.First, draft.SharedOffsets, pair.Second, applied.SharedOffsets));
    }

    internal FaceTrackingArchive MarkApplied()
    {
        var current = Edits ?? throw new InvalidDataException("没有可应用的曲线草稿。");
        var previous = CreateDraft(applied: true).Capture();
        var visible = current.Curves.Zip(FaceTrackingLayout.Curves)
            .Where(pair => pair.First.Visible).SelectMany(pair => new[] { pair.Second.Start, pair.Second.End })
            .ToHashSet(StringComparer.Ordinal);
        foreach (var endpoint in visible)
        {
            if (current.Shared.TryGetValue(endpoint, out var offset))
                previous.Shared[endpoint] = offset;
            else
                previous.Shared.Remove(endpoint);
        }
        var solved = current.Curves.Zip(previous.Curves)
            .Select(pair => pair.First.Visible ? pair.First : pair.Second).ToArray();
        return this with { Version = 2, AppliedEdits = new(solved, previous.Shared) };
    }

    internal FaceTrackingArchive MarkAutomaticHeadSolved()
    {
        if (AppliedEdits is not null)
            throw new InvalidDataException("当前头部已应用过曲线修正。请先恢复原拟合再自动求解。");
        var baseline = new ContourDraft(Curves).Capture();
        return this with { Version = 2, Edits = Edits ?? baseline, AppliedEdits = baseline, AutomaticHeadSolved = true };
    }

    internal Bitmap OpenPicture()
    {
        try
        {
            using var input = new MemoryStream(Picture, writable: false);
            using var bitmap = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
            if (bitmap.Width != FaceTrackingFrame.Edge || bitmap.Height != FaceTrackingFrame.Edge)
                throw new InvalidDataException("面部追踪图像的分辨率无效。");
            return new Bitmap(bitmap);
        }
        catch (Exception error) when (error is ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException("面部追踪图像损坏。", error);
        }
    }

    private void Validate(string sourceSha256)
    {
        if (Version is not (1 or 2) || (Version == 2) != (AppliedEdits is not null) ||
            AutomaticHeadSolved && AppliedEdits is null || CreatorCustomHead && !AutomaticHeadSolved ||
            AppliedEdits is not null && Edits is null || SourceSha256 is not { Length: 64 } ||
            !SourceSha256.Equals(sourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !Frame.IsValid || !Style.IsValid || !IsPicture(Picture))
            throw new InvalidDataException("面部追踪草稿的源 GLB、取景或图像不匹配。");
        _ = CreateDraft();
        if (AppliedEdits is not null)
            _ = CreateDraft(applied: true);
    }

    internal static bool IsPicture(byte[]? data) =>
        data is { Length: >= 33 and <= PictureLimit } &&
        data.AsSpan(0, 16).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82 }) &&
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4)) == FaceTrackingFrame.Edge &&
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4)) == FaceTrackingFrame.Edge;
}
