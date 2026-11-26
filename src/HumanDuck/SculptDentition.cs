using System.Numerics;

namespace HumanDuck;

internal readonly record struct SculptDentalPlacement(float Upper, float Lower)
{
    internal const int RangeMm = 100;
    internal bool IsEmpty => this == default;
    internal bool IsValid => MathF.Abs(Upper) <= RangeMm / 1000f && MathF.Abs(Lower) <= RangeMm / 1000f;
    internal Vector3 At(Vector2 weights) => new(0, 0, weights.X * Upper + weights.Y * Lower);
}

internal sealed class SculptDentition(Vector2[] weights, DccSkinWeights skin, byte[] arches)
{
    internal ReadOnlySpan<Vector2> Weights => weights;

    internal static SculptDentition? Create(DnaDocument document, Scene face, CancellationToken token)
    {
        if (face.FaceRig is not { } rig ||
            !face.Parts.Any(part => part.Node.StartsWith("teeth_", StringComparison.OrdinalIgnoreCase)))
            return null;
        int upper = Array.FindIndex(rig.Joints, joint => joint.Name == "FACIAL_C_TeethUpper");
        int lower = Array.FindIndex(rig.Joints, joint => joint.Name == "FACIAL_C_TeethLower");
        if (upper < 0 || lower < 0 || document.ReadSculptDentalWeights(token) is not { } weights)
            return null;
        return new(weights, document.ReadDccSkinWeights(token), SculptAttachmentPreview.Branches(rig, upper, lower));
    }

    internal Scene Preview(Scene scene, SculptDentalPlacement placement, bool posed)
    {
        if (placement.IsEmpty)
            return scene;
        var preview = SculptAttachmentPreview.Apply(scene, skin, arches, new(0, 0, placement.Upper),
            new(0, 0, placement.Lower), vertex => placement.At(weights[vertex]), posed);
        if (preview.LiveFace is not { SalivaDetails.Length: > 0 } face)
            return preview;
        var details = Array.ConvertAll(face.SalivaDetails, detail => detail with { Rest = detail.Rest + placement.At(detail.Dental) });
        return preview with { LiveFace = face with { SalivaDetails = details } };
    }

    internal void ValidateReadback(Scene original, Scene written, SculptDentalPlacement placement)
    {
        var before = original.LiveFace?.Rest ?? original.RestPositions;
        var after = written.LiveFace?.Rest ?? written.RestPositions;
        if (before.Length < weights.Length || after.Length != weights.Length)
            throw new InvalidDataException("写回后的牙列顶点无法对应。");
        for (int i = 0; i < weights.Length; i++)
        {
            if (weights[i] != Vector2.Zero && Vector3.DistanceSquared(before[i] + placement.At(weights[i]), after[i]) > .00002f * .00002f)
                throw new InvalidDataException("写回后的牙列位置与雕刻预览不同。");
        }
        var oldDetails = original.LiveFace?.SalivaDetails ?? [];
        var newDetails = written.LiveFace?.SalivaDetails ?? [];
        if (oldDetails.Length != newDetails.Length)
            throw new InvalidDataException("写回后的口腔附属网格无法对应。");
        for (int i = 0; i < oldDetails.Length; i++)
        {
            var beforeDetail = oldDetails[i];
            var afterDetail = newDetails[i];
            if (beforeDetail.Index != afterDetail.Index || Vector3.DistanceSquared(beforeDetail.Rest + placement.At(beforeDetail.Dental),
                afterDetail.Rest) > .00002f * .00002f)
                throw new InvalidDataException("写回后的口腔附属网格与适配预览不同。");
        }
    }
}
