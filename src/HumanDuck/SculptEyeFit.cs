using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptEyePlacement(Vector3 Left, Vector3 Right, uint FollowLids = 0)
{
    internal const float MaximumMove = .035f;
    internal bool IsEmpty => this == default;
    internal uint OrbitBits => FollowLids & 6u;
    internal bool FitsOrbit(int side) => side >= 0 && (OrbitBits & (2u << side)) != 0;
    internal Vector3 Move(int side) => side == 0 ? Left : Right;
    internal bool IsValid => FollowLids <= 7 && (FollowLids <= 1 || (FollowLids & 1) != 0) && Left.LengthSquared() <= MaximumMove * MaximumMove &&
        Right.LengthSquared() <= MaximumMove * MaximumMove;
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SculptLidLink(int A, int B, int C, Vector3 Weights, int Side)
{
    internal Vector3 Offset(Vector3[] offsets, SculptEyePlacement eyes) => A < 0 ? Vector3.Zero : eyes.FitsOrbit(Side) ? eyes.Move(Side) :
        offsets[A] * Weights.X + offsets[B] * Weights.Y + offsets[C] * Weights.Z;
}

internal sealed class SculptEyeFit(DnaSculptBasis basis, MeshPart[] globes, int[][] rims, int[] render, DccSkinWeights skin,
    int[] roots, byte[][] branches, byte[] globeByVertex, SculptLidLink[] links, float[] lidDistance, float[][] orbitDistance)
{
    internal static readonly SculptPreviewPose[] Poses =
        [SculptPreviewPose.Neutral, SculptPreviewPose.Blink, SculptPreviewPose.HalfBlink, SculptPreviewPose.LookUp, SculptPreviewPose.LookDown];
    internal const float LidRegionRadius = .012f;
    private const float MaximumOrbitRegion = .026f;

    internal sealed record GlobeResult(SculptEyePlacement Placement, float PenetrationBeforeMm, float PenetrationAfterMm);

    private readonly record struct EyeContactScore(float Error, float PeakPenetration, float AveragePenetration)
    {
        internal float Cost => Error + PeakPenetration * .65f + AveragePenetration * 3;
    }

    internal sealed record LidResult(Vector3[] Offsets, uint[] Issues, float PeakMm, bool Follow,
        float BlinkGapBeforeMm, float BlinkGapAfterMm, bool LocalFitSafe, uint OrbitBits = 0);

    internal static SculptEyeFit? Create(DnaDocument document, Scene face, DnaSculptBasis basis,
        SurfaceSculpt tool, CancellationToken token)
    {
        if (!SculptFaceProtection.Supports(basis) || face.FaceRig is not { } rig ||
            !document.Metadata.Controls.Any(control => control.Name == "CTRL_L_eye.ty") ||
            !document.Metadata.Controls.Any(control => control.Name == "CTRL_R_eye.ty"))
            return null;
        var left = face.Parts.FirstOrDefault(part => part.Node.StartsWith("eyeLeft_", StringComparison.OrdinalIgnoreCase));
        var right = face.Parts.FirstOrDefault(part => part.Node.StartsWith("eyeRight_", StringComparison.OrdinalIgnoreCase));
        int leftRoot = Array.FindIndex(rig.Joints, joint => joint.Name == "FACIAL_L_Eye");
        int rightRoot = Array.FindIndex(rig.Joints, joint => joint.Name == "FACIAL_R_Eye");
        if (left is null || right is null || leftRoot < 0 || rightRoot < 0)
            return null;
        MeshPart[] globes = [left, right];
        var globeByVertex = new byte[face.Vertices.Length];
        for (int eye = 0; eye < 2; eye++)
        {
            var globe = globes[eye];
            foreach (uint vertex in face.Indices.AsSpan(globe.FirstIndex, globe.IndexCount))
                globeByVertex[vertex] = (byte)(eye + 1);
        }
        var rim = SculptFaceProtection.EyelidRim;
        int[][] rims = [rim[..60].ToArray(), rim[60..].ToArray()];
        var point = basis.Positions[rims[0][0]];
        if (Vector3.DistanceSquared(point, rig.Positions[leftRoot]) > Vector3.DistanceSquared(point, rig.Positions[rightRoot]))
            (rims[0], rims[1]) = (rims[1], rims[0]);
        var groups = Enumerable.Range(0, 4).Select(mask => SculptAttachmentPreview.Branches(rig, leftRoot, rightRoot,
            name => (mask & 1) != 0 && EyeOrbitJoint(name, "FACIAL_L_Eyelid", "FACIAL_L_EyeCorner") ? (byte)1 :
                (mask & 2) != 0 && EyeOrbitJoint(name, "FACIAL_R_Eyelid", "FACIAL_R_EyeCorner") ? (byte)2 : (byte)0)).ToArray();
        return new(basis, globes, rims, basis.FirstRenderVertex(), document.ReadDccSkinWeights(token),
            [leftRoot, rightRoot], groups, globeByVertex, document.ReadSculptLidLinks(token),
            tool.EyelidDistances(LidRegionRadius, token), rims.Select(ring => tool.EyelidDistances(ring, MaximumOrbitRegion, token)).ToArray());

        static bool EyeOrbitJoint(string name, string lid, string corner) =>
            name.StartsWith(lid, StringComparison.OrdinalIgnoreCase) || name.StartsWith(corner, StringComparison.OrdinalIgnoreCase);
    }

    internal Scene Preview(Scene scene, SculptEyePlacement placement, Vector3[] offsets, bool posed)
    {
        if (placement.IsEmpty)
            return scene;
        var preview = SculptAttachmentPreview.Apply(scene, skin, branches[placement.OrbitBits >> 1], placement.Left, placement.Right,
            vertex => VertexOffset(vertex, placement, offsets), posed);
        if (preview.LiveFace is not { EyeDetails.Length: > 0 } face)
            return preview;
        var details = Array.ConvertAll(face.EyeDetails, detail => detail with
        {
            Rest = detail.Rest + DetailOffset(detail, placement, offsets)
        });
        return preview with { LiveFace = face with { EyeDetails = details } };
    }

    private static Vector3 DetailOffset(SculptEyeDetail detail, SculptEyePlacement placement, Vector3[] offsets) => detail.Side switch
    {
        0 => placement.Left,
        1 => placement.Right,
        _ => placement.FollowLids != 0 ? detail.Skin.Offset(offsets, placement) : Vector3.Zero
    };

    private Vector3 VertexOffset(int vertex, SculptEyePlacement placement, Vector3[] offsets) => globeByVertex[vertex] switch
    {
        1 => placement.Left,
        2 => placement.Right,
        _ => placement.FollowLids != 0 ? links[vertex].Offset(offsets, placement) : Vector3.Zero
    };

    internal GlobeResult FitGlobes(SculptEyePlacement current, Vector3[] offsets, IReadOnlyList<Scene> source,
        IReadOnlyList<Scene> sculpt, CancellationToken token)
    {
        var left = Fit(0, current.Left);
        var right = Fit(1, current.Right);
        return new(current with { Left = left.Shift, Right = right.Shift }, MathF.Max(left.Before.PeakPenetration, right.Before.PeakPenetration) * 1000,
            MathF.Max(left.After.PeakPenetration, right.After.PeakPenetration) * 1000);

        (Vector3 Shift, EyeContactScore Before, EyeContactScore After) Fit(int side, Vector3 existing)
        {
            var rim = rims[side];
            var median = new Vector3(Median(0), Median(1), Median(2));
            // Small changes can follow the whole rim. Across a sheared socket, also measure the adjacent lid skin.
            bool largeEdit = median.LengthSquared() > .004f * .004f || rim.Max(raw => (offsets[raw] - median).LengthSquared()) > .004f * .004f;
            int[] probes = largeEdit ? ContactVertices(side, source[0].FaceRig!) : rim;
            if (existing == Vector3.Zero && probes.All(raw => offsets[raw] == Vector3.Zero))
                return (existing, default, default);
            var surfaces = source.Select(scene => new SculptEyeGlobe(scene, globes[side], token)).ToArray();
            var clearances = source.Select((scene, pose) => probes.Select(raw =>
                surfaces[pose].SignedDistance(scene.Vertices[render[raw]].Position)).ToArray()).ToArray();
            int parent = source[0].FaceRig!.Joints[roots[side]].Parent;
            var rotations = source.Select((scene, pose) => pose != 0 && parent >= 0 && scene.FaceRig?.SkinTransforms is { } palette
                ? palette[parent] : Matrix4x4.Identity).ToArray();
            var before = Score(existing);
            var best = before;
            var result = existing;
            if (Vector3.DistanceSquared(existing, median) >= .00005f * .00005f)
                foreach (float scale in new[] { 1f, .75f, .5f, .25f })
                    Consider(Vector3.Lerp(existing, median, scale));
            if (largeEdit && best.PeakPenetration > .0005f)
            {
                float step = Math.Clamp((median - existing).Length() * .32f, .001f, .005f);
                Vector3[] axes = [Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY];
                for (int level = 0; level < 5; level++, step *= .5f)
                    for (int sweep = 0; sweep < 2; sweep++)
                    {
                        var start = result;
                        foreach (var axis in axes)
                        {
                            var centre = result;
                            Consider(centre + axis * step);
                            Consider(centre - axis * step);
                        }
                        if (start == result)
                            break;
                    }
            }
            return (result, before, best);

            void Consider(Vector3 shift)
            {
                float length = shift.Length();
                if (length > SculptEyePlacement.MaximumMove)
                    shift *= (SculptEyePlacement.MaximumMove - .000001f) / length;
                if (Vector3.DistanceSquared(shift, existing) < .00005f * .00005f)
                    return;
                var candidate = Score(shift);
                if (candidate.Cost + .000005f < best.Cost && candidate.PeakPenetration <= before.PeakPenetration + .0002f)
                {
                    best = candidate;
                    result = shift;
                }
            }

            float Median(int axis)
            {
                var values = rim.Select(raw => offsets[raw][axis]).Order().ToArray();
                return (values[29] + values[30]) / 2;
            }

            EyeContactScore Score(Vector3 shift)
            {
                float error = 0, peak = 0, sum = 0;
                for (int pose = 0; pose < source.Count; pose++)
                {
                    token.ThrowIfCancellationRequested();
                    var motion = Vector3.TransformNormal(shift, rotations[pose]);
                    for (int i = 0; i < probes.Length; i++)
                    {
                        var point = sculpt[pose].Vertices[render[probes[i]]].Position - motion;
                        float baseline = clearances[pose][i];
                        float distance = surfaces[pose].SignedDistance(point);
                        error += MathF.Abs(distance - baseline);
                        float penetration = MathF.Max(0, MathF.Min(baseline, 0) - distance);
                        peak = MathF.Max(peak, penetration);
                        sum += penetration;
                    }
                }
                int count = probes.Length * source.Count;
                return new(error / count, peak, sum / count);
            }
        }
    }

    private int[] ContactVertices(int side, SceneRigPose neutral)
    {
        var centre = neutral.Positions[roots[side]];
        var other = neutral.Positions[roots[1 - side]];
        var nearby = Enumerable.Range(0, lidDistance.Length).Where(raw => lidDistance[raw] < .005f && render[raw] >= 0 &&
            Vector3.DistanceSquared(basis.Positions[raw], centre) < Vector3.DistanceSquared(basis.Positions[raw], other)).ToArray();
        int step = Math.Max(1, nearby.Length / 160);
        return rims[side].Concat(nearby.Where((_, i) => i % step == 0)).Distinct().ToArray();
    }

    internal LidResult FitLids(DnaDocument document, Vector3[] offsets, Scene sourceBlink, CancellationToken token,
        SculptEyePlacement eyes = default, float orbitRegion = MaximumOrbitRegion)
    {
        var movable = Enumerable.Range(0, lidDistance.Length).Select(raw => (byte)(lidDistance[raw] < LidRegionRadius ||
            eyes.FitsOrbit(0) && orbitDistance[0][raw] < orbitRegion || eyes.FitsOrbit(1) && orbitDistance[1][raw] < orbitRegion ? 1 : 0)).ToArray();
        var baseline = document.FitSculptEyelids(basis, offsets, movable, token, eyes);
        var fit = baseline;
        var geometry = SurfaceSculpt.BuildPoseGeometry(sourceBlink, basis, skin, token);
        var rebound = eyes.OrbitBits == 0 ? sourceBlink : Preview(sourceBlink, eyes, offsets, posed: true);
        var pairs = rims.SelectMany(rim => Enumerable.Range(1, 29).Select(i => (Upper: rim[i], Lower: rim[i + 30])))
            .Where(pair => Vector3.Distance(geometry.Positions[pair.Upper], geometry.Positions[pair.Lower]) < .002f).ToArray();
        float gapBefore = Gap(offsets);
        var nudged = CloseGaps(fit.Offsets);
        if (nudged is not null)
        {
            var closed = document.FitSculptEyelids(basis, nudged, movable, token, eyes);
            if (Safe(closed.Issues, baseline.Issues) && Gap(closed.Offsets) < Gap(fit.Offsets) - .00002f)
                fit = closed;
        }
        bool safe = Safe(fit.Issues, baseline.Issues);
        if (!safe)
            fit = (offsets, baseline.Issues);
        for (int i = 0; i < baseline.Issues.Length; i += 2)
        {
            fit.Issues[i + 1] = safe ? fit.Issues[i + 1] : baseline.Issues[i];
            fit.Issues[i] = baseline.Issues[i];
        }
        float peak = offsets.Zip(fit.Offsets, Vector3.Distance).DefaultIfEmpty().Max() * 1000;
        bool follow = safe && fit.Offsets.Where((_, raw) => movable[raw] != 0).Any(offset => offset.LengthSquared() > 1e-10f);
        return new(fit.Offsets, fit.Issues, peak, follow, gapBefore * 1000, Gap(fit.Offsets) * 1000, safe, eyes.OrbitBits);

        Vector3 PosePoint(int raw, Vector3[] field) => rebound.Vertices[render[raw]].Position + Vector3.TransformNormal(field[raw], geometry.Forward[raw]);

        float Gap(Vector3[] field) => pairs.Select(pair => MathF.Max(0,
            Vector3.Distance(PosePoint(pair.Upper, field), PosePoint(pair.Lower, field)) -
            Vector3.Distance(geometry.Positions[pair.Upper], geometry.Positions[pair.Lower]))).DefaultIfEmpty().Max();

        Vector3[]? CloseGaps(Vector3[] field)
        {
            var seeds = new Dictionary<int, Vector3>();
            foreach (var (upper, lower) in pairs)
            {
                var gap = PosePoint(upper, field) - PosePoint(lower, field);
                float length = gap.Length();
                float excess = length - Vector3.Distance(geometry.Positions[upper], geometry.Positions[lower]);
                if (excess < .0005f || !geometry.Movable[upper] || !geometry.Movable[lower])
                    continue;
                var adjustment = gap / length * MathF.Min(excess * .38f, .00035f);
                seeds[upper] = Vector3.TransformNormal(-adjustment, geometry.Inverse[upper]);
                seeds[lower] = Vector3.TransformNormal(adjustment, geometry.Inverse[lower]);
            }
            if (seeds.Count == 0)
                return null;
            var result = (Vector3[])field.Clone();
            for (int raw = 0; raw < result.Length; raw++)
            {
                if (lidDistance[raw] > .003f)
                    continue;
                if (seeds.TryGetValue(raw, out var exact))
                {
                    result[raw] += exact;
                    continue;
                }
                float best = .003f;
                var motion = Vector3.Zero;
                foreach (var (seed, shift) in seeds)
                {
                    float distance = Vector3.Distance(basis.Positions[raw], basis.Positions[seed]);
                    if (distance >= best)
                        continue;
                    best = distance;
                    motion = shift;
                }
                float influence = 1 - best / .003f;
                result[raw] += motion * (influence * influence);
            }
            return result;
        }

        static bool Safe(uint[] candidate, uint[] original)
        {
            for (int i = 0; i < original.Length; i += 2)
                if (candidate[i + 1] > original[i])
                    return false;
            return true;
        }
    }

    internal LidResult FitLidsToPlacedEyes(DnaDocument document, Vector3[] originalOffsets, Scene blink,
        SculptEyePlacement placement, LidResult firstFit, CancellationToken token)
    {
        uint orbit = placement.OrbitBits;
        const float largeMove = .006f;
        for (int side = 0; side < rims.Length; side++)
            if (placement.Move(side).LengthSquared() > largeMove * largeMove)
                orbit |= 2u << side;
        if (orbit == 0)
            return firstFit;

        var seatedEyes = placement with { FollowLids = orbit | 1u };
        foreach (float radius in new[] { .018f, .022f, MaximumOrbitRegion })
        {
            token.ThrowIfCancellationRequested();
            var seated = new Vector3[originalOffsets.Length];
            for (int raw = 0; raw < seated.Length; raw++)
            {
                float left = Weight(0, raw, radius), right = Weight(1, raw, radius);
                float sum = left + right;
                seated[raw] = firstFit.Offsets[raw] * MathF.Max(0, 1 - sum) +
                    (placement.Left * left + placement.Right * right) / MathF.Max(1, sum);
            }
            var fitted = FitLids(document, seated, blink, token, seatedEyes, radius);
            if (!fitted.LocalFitSafe || Enumerable.Range(0, fitted.Issues.Length / 2)
                .Any(pose => fitted.Issues[pose * 2 + 1] > firstFit.Issues[pose * 2 + 1]) ||
                fitted.BlinkGapAfterMm > firstFit.BlinkGapAfterMm + .1f)
                continue;

            for (int pose = 0; pose < fitted.Issues.Length; pose += 2)
                fitted.Issues[pose] = firstFit.Issues[pose];
            return fitted with { PeakMm = fitted.Offsets.Zip(originalOffsets, Vector3.Distance).Max() * 1000,
                BlinkGapBeforeMm = firstFit.BlinkGapBeforeMm, Follow = true };
        }
        return firstFit;

        float Weight(int side, int raw, float radius)
        {
            if (!seatedEyes.FitsOrbit(side))
                return 0;
            // Transfer the inner rim and its attachments as a unit. Taper into the existing sculpt outside the aperture.
            const float innerRim = .0035f;
            float x = Math.Clamp((radius - orbitDistance[side][raw]) / (radius - innerRim), 0, 1);
            return x * x * (3 - 2 * x);
        }
    }

    internal void ValidateReadback(Scene original, Scene written, SculptEyePlacement placement, Vector3[] fitted)
    {
        var before = original.LiveFace?.Rest ?? original.RestPositions;
        var after = written.LiveFace?.Rest ?? written.RestPositions;
        const float toleranceSquared = .00002f * .00002f;
        if (original.FaceRig is not { } oldRig || written.FaceRig is not { } newRig || after.Length != globeByVertex.Length ||
            newRig.Positions.Length != oldRig.Positions.Length)
            throw new InvalidDataException("写回后的眼部绑定与雕刻预览无法对应。");
        for (int i = 0; i < after.Length; i++)
        {
            if ((globeByVertex[i] != 0 || placement.FollowLids != 0 && links[i].A >= 0) &&
                Vector3.DistanceSquared(before[i] + VertexOffset(i, placement, fitted), after[i]) > toleranceSquared)
                throw new InvalidDataException("写回后的眼部网格与适配预览不同。");
        }
        var groups = branches[placement.OrbitBits >> 1];
        for (int joint = 0; joint < groups.Length; joint++)
        {
            int side = groups[joint] - 1;
            if (side >= 0 && Vector3.DistanceSquared(oldRig.Positions[joint] + placement.Move(side), newRig.Positions[joint]) > toleranceSquared)
                throw new InvalidDataException($"写回后的眼部关节 {oldRig.Joints[joint].Name} 与适配预览不同。");
        }
        var oldDetails = original.LiveFace?.EyeDetails ?? [];
        var newDetails = written.LiveFace?.EyeDetails ?? [];
        if (oldDetails.Length != newDetails.Length)
            throw new InvalidDataException("写回后的眼球外壳与眼缘网格无法对应。");
        for (int i = 0; i < oldDetails.Length; i++)
            if (oldDetails[i].Index != newDetails[i].Index || Vector3.DistanceSquared(newDetails[i].Rest,
                oldDetails[i].Rest + DetailOffset(oldDetails[i], placement, fitted)) > toleranceSquared)
                throw new InvalidDataException("写回后的眼球外壳或眼缘与适配预览不同。");
    }
}
