using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyNeckToWaistFrame(float BodyLow, float BodyHigh, float HeadLow, float HeadHigh,
    float CenterX, float ArmStart, Vector3 NeckStart, Vector3 LowerNeck, Vector3 UpperNeck, Vector3 Shoulder,
    float StartRadius, float LowerRadius, float ShoulderRadius)
{
    private const float NeckSlope = .60f;

    internal static BodyNeckToWaistFrame Create(BodyMeasurementSnapshot snapshot, Vector3 shoulder, ReadOnlySpan<Vector3> collar)
    {
        var guide = snapshot.Contours;
        var waist = guide["Neck to Waist"].Points;
        var neck = guide["Neck Length"].Points;

        float bodyLow = MathF.Max(guide["Waist"].Points.Max(p => p.Y), guide["Rise"].Points.Max(p => p.Y)) + .20f;
        float bodyHigh = collar.ToArray().Average(p => p.Y) + .75f;
        float headLow = float.NegativeInfinity;
        float armStart = 0;
        foreach (var p in collar)
        {
            headLow = MathF.Max(headLow, Axial(p) + .20f);
            armStart = MathF.Max(armStart, MathF.Abs(p.X - waist[0].X) + .20f);
        }
        float headHigh = guide["Neck"].Points.Min(Axial) - .15f;
        if (bodyHigh - bodyLow < 4 || headHigh - headLow < 2)
            throw new InvalidDataException("当前人物的领口和腰部之间缺少可用的颈至腰长过渡区。");

        var mirrored = shoulder with { X = 2 * waist[0].X - shoulder.X };
        float startRadius = Radius(waist[0], collar, 4.4f);
        float lowerRadius = Radius(neck[1], collar, 4.4f);
        float shoulderRadius = MathF.Min(Radius(shoulder, collar, 4.7f), Radius(mirrored, collar, 4.7f));
        return new(bodyLow, bodyHigh, headLow, headHigh, waist[0].X, armStart, waist[0], neck[1], neck[0],
            shoulder, startRadius, lowerRadius, shoulderRadius);
    }

    private static float Radius(Vector3 center, ReadOnlySpan<Vector3> ring, float limit)
    {
        float radius = limit;
        foreach (var point in ring) radius = MathF.Min(radius, Vector3.Distance(center, point) - .25f);
        if (radius < 2)
            throw new InvalidDataException("当前人物的颈部量线距离头身领口太近，无法安全调整颈至腰长。");
        return radius;
    }

    internal float Trunk(Vector3 point) => Smooth(BodyLow, BodyHigh, point.Y);
    internal float Upper(Vector3 point) => Smooth(HeadLow, HeadHigh, Axial(point));
    internal float Arm(Vector3 point, float armWeight) =>
        Smooth(.25f, .85f, armWeight) * Smooth(ArmStart, ArmStart + 4.5f, MathF.Abs(point.X - CenterX));

    internal Vector3 ControlWeights(Vector3 point)
    {
        var shoulderPoint = point with { X = Shoulder.X >= CenterX
            ? CenterX + MathF.Abs(point.X - CenterX) : CenterX - MathF.Abs(point.X - CenterX) };
        float support = 1 - Smooth(HeadHigh - 1, HeadHigh, Axial(point));
        return new Vector3(Weight(NeckStart, StartRadius, point), Weight(LowerNeck, LowerRadius, point),
            Weight(Shoulder, ShoulderRadius, shoulderPoint)) * support;
    }

    private static float Weight(Vector3 center, float radius, Vector3 point) =>
        1 - Smooth(0, radius, Vector3.Distance(center, point));
    private static float Axial(Vector3 point) => point.Y + NeckSlope * point.Z;

    internal static float Smooth(float low, float high, float value)
    {
        float t = Math.Clamp((value - low) / (high - low), 0, 1);
        return t * t * (3 - 2 * t);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyNeckToWaistWarp(BodyNeckToWaistFrame Frame,
    float CollarCm, float ArmCm, float HeadCm, float HeadBackCm, Vector3 Controls)
{
    internal bool IsTorsoStretch => CollarCm != 0 && CollarCm == ArmCm && CollarCm == HeadCm &&
        HeadBackCm == 0 && Controls == Vector3.Zero;

    internal Vector3 HeadMovement(Vector3 point)
    {
        float carrier = CollarCm * Frame.Trunk(point);
        if (IsTorsoStretch)
            return new(0, carrier, 0);
        float upper = Frame.Upper(point);
        return new(0, carrier + upper * (HeadCm - carrier) + Vector3.Dot(Controls, Frame.ControlWeights(point)),
            upper * HeadBackCm);
    }

    internal Vector3 BodyMovement(Vector3 point, float armWeight)
    {
        float carrier = CollarCm * Frame.Trunk(point);
        float arm = Frame.Arm(point, armWeight);
        return new(0, carrier + arm * (ArmCm - carrier), 0);
    }
}

internal sealed class BodyNeckToWaistField
{
    private readonly Vector3[] head;
    private readonly Vector3[] body;
    private readonly float[] armWeights;
    // Upper Shoulder Height anchor in the authored atlas. The display contour projects it onto the vertical axis.
    private const int ShoulderHeightVertex = 5906;
    private readonly BodyNeckToWaistFrame frame;
    private readonly BodyNeckToWaistFrame torsoFrame;
    private readonly Vector3 apex;
    private readonly Vector3[] neckToWaist;
    private readonly float neckToWaistCm;
    internal bool SupportsTorsoStretch { get; }

    internal BodyNeckToWaistField(DnaDocument bodyDocument, BodyMeasurementSnapshot snapshot, ReadOnlySpan<Vector3> head,
        ReadOnlySpan<Vector3> bodyPositions, CancellationToken token)
        : this(bodyDocument.ReadNeckToWaistBasis(bodyPositions.Length, token), snapshot, head, bodyPositions)
    {
    }

    internal BodyNeckToWaistField((float[] ArmWeights, Vector3[] Collar) basis, BodyMeasurementSnapshot snapshot,
        ReadOnlySpan<Vector3> head, ReadOnlySpan<Vector3> bodyPositions)
    {
        this.head = head.ToArray();
        body = bodyPositions.ToArray();
        armWeights = basis.ArmWeights;
        frame = BodyNeckToWaistFrame.Create(snapshot, this.head[ShoulderHeightVertex], basis.Collar);
        torsoFrame = frame with
        {
            BodyLow = snapshot.Contours["Waist"].Points.Max(point => point.Y) + .20f,
            BodyHigh = snapshot.Contours["Chest"].Points.Min(point => point.Y) - .20f
        };
        SupportsTorsoStretch = torsoFrame.BodyHigh - torsoFrame.BodyLow >= 4 &&
            basis.Collar.All(point => point.Y >= torsoFrame.BodyHigh);
        apex = snapshot.Contours["Shoulder to Apex"].Points[^1];
        neckToWaist = snapshot.Contours["Neck to Waist"].Points;
        neckToWaistCm = snapshot.Values["Neck to Waist"];
    }

    internal BodyNeckToWaistWarp CreateTorsoStretch(float deltaCm, CancellationToken token)
    {
        float span = torsoFrame.BodyHigh - torsoFrame.BodyLow;
        if (!SupportsTorsoStretch)
            throw new ExactBodyCandidateRejectedException("腰和胸之间缺少可用的躯干变形区。");
        return Warp(ExactBodyTargetSolver.SolveLocalOffset(BodyMeasure.NeckToWaist, neckToWaistCm + deltaCm,
            neckToWaistCm, amount => PredictLength(Warp(amount)), token, precisionCm: .0002f));

        BodyNeckToWaistWarp Warp(float amount)
        {
            // The trunk changes only Y, with a maximum smoothstep derivative of 1.5 / span.
            // Keep that vertical map monotone and bound its expansion. Mesh checks cover the arm blend.
            float steepestSlope = 1 + 1.5f * amount / span;
            if (!(steepestSlope >= .15f && steepestSlope <= 4))
                throw new ExactBodyCandidateRejectedException("目标颈至腰长会使躯干局部过度伸展或收缩。");
            return new(torsoFrame, amount, amount, amount, 0, Vector3.Zero);
        }
    }

    internal BodyNeckToWaistWarp CreateWarp(float deltaCm, bool heightPinned, bool neckLengthPinned = false,
        bool shoulderApexPinned = false, bool neckPinned = false, float? neckLengthDeltaCm = null,
        CancellationToken token = default)
    {
        if (!float.IsFinite(deltaCm))
            throw new ExactBodyCandidateRejectedException($"现有颈至腰变形无法求解 {neckToWaistCm + deltaCm:0.00} cm。");
        if (neckLengthDeltaCm is { } length && !float.IsFinite(length))
            throw new ExactBodyCandidateRejectedException("现有颈部变形未能同时达到颈至腰长和颈长目标。");
        bool changesNeckLength = neckLengthDeltaCm.GetValueOrDefault() != 0;
        if (deltaCm == 0 && !changesNeckLength)
            return new(this.frame, 0, 0, 0, 0, Vector3.Zero);

        float zeroLength = changesNeckLength ? PredictLength(Warp(0)) : neckToWaistCm;
        return Warp(ExactBodyTargetSolver.SolveLocalOffset(BodyMeasure.NeckToWaist, neckToWaistCm + deltaCm,
            zeroLength, amplitude => PredictLength(Warp(amplitude)), token, precisionCm: .0002f));

        BodyNeckToWaistWarp Warp(float amplitude) =>
            CreateWarpForAmplitude(amplitude, heightPinned, neckLengthPinned, shoulderApexPinned, neckPinned, neckLengthDeltaCm);
    }

    private float PredictLength(BodyNeckToWaistWarp warp)
    {
        var last = neckToWaist[0] + warp.HeadMovement(neckToWaist[0]);
        float length = 0;
        for (int i = 1; i < neckToWaist.Length; i++)
        {
            // The authored atlas crosses from the head into the body after the third midline vertex.
            var point = neckToWaist[i];
            var next = point + (i < 3 ? warp.HeadMovement(point) : warp.BodyMovement(point, 0));
            length += Vector3.Distance(last, next);
            last = next;
        }
        return length;
    }

    private BodyNeckToWaistWarp CreateWarpForAmplitude(float amountCm, bool heightPinned, bool neckLengthPinned,
        bool shoulderApexPinned, bool neckPinned, float? neckLengthDeltaCm)
    {
        if (amountCm == 0 && neckLengthDeltaCm.GetValueOrDefault() == 0)
            return new(this.frame, 0, 0, 0, 0, Vector3.Zero);

        // Use the measured ratio of Creator's regional motion to its attained neck-to-waist delta.
        float headMove = heightPinned ? 0 : .90f * amountCm;
        float headBack = heightPinned ? 0 : -.14f * amountCm;
        float neckDelta = neckLengthDeltaCm ?? (heightPinned || neckLengthPinned ? 0 : .50f * amountCm);
        var support = neckPinned
            ? frame with { HeadHigh = MathF.Max(frame.HeadLow + 2, frame.HeadHigh - .50f) }
            : frame;
        float collar = (heightPinned ? .35f : .46f) * amountCm;
        float arm = (heightPinned ? .35f : .59f) * amountCm;
        var warp = new BodyNeckToWaistWarp(support, collar, arm, headMove, headBack, Vector3.Zero);
        var top = support.UpperNeck + warp.HeadMovement(support.UpperNeck);
        var bottom = support.LowerNeck + warp.HeadMovement(support.LowerNeck);
        float target = Vector3.Distance(support.UpperNeck, support.LowerNeck) + neckDelta;
        float dx = top.X - bottom.X, dz = top.Z - bottom.Z;
        float ySquared = target * target - dx * dx - dz * dz;
        if (!(target > 0 && ySquared > 0 && float.IsFinite(ySquared)))
            throw new ExactBodyCandidateRejectedException("现有颈部变形未能同时达到颈长和颈至腰长目标。");
        float shoulderMove = shoulderApexPinned ? warp.BodyMovement(apex, 0).Y : (heightPinned ? .64f : .75f) * amountCm;
        var desired = new Vector3(1.02f * amountCm - warp.HeadMovement(support.NeckStart).Y,
            top.Y - MathF.Sqrt(ySquared) - bottom.Y, shoulderMove - warp.HeadMovement(support.Shoulder).Y);

        Vector3 row1 = support.ControlWeights(support.NeckStart);
        Vector3 row2 = support.ControlWeights(support.LowerNeck);
        Vector3 row3 = support.ControlWeights(support.Shoulder);
        Vector3 a = Vector3.Cross(row2, row3);
        float determinant = Vector3.Dot(row1, a);
        if (!(MathF.Abs(determinant) > .15f))
            throw new InvalidDataException("当前人物的颈部与肩部量线过近，无法分配颈至腰长位移。");
        Vector3 controls = (desired.X * a + desired.Y * Vector3.Cross(row3, row1) +
            desired.Z * Vector3.Cross(row1, row2)) / determinant;
        return warp with { Controls = controls };
    }

    internal void Fill(BodyNeckToWaistWarp warp, Span<Vector3> headOutput, Span<Vector3> bodyOutput)
    {
        if (headOutput.Length != head.Length || bodyOutput.Length != body.Length)
            throw new ArgumentException("颈至腰长预览的输出不匹配测量网格。");
        for (int i = 0; i < head.Length; ++i)
            headOutput[i] = head[i] + warp.HeadMovement(head[i]);
        for (int i = 0; i < body.Length; ++i)
            bodyOutput[i] = body[i] + warp.BodyMovement(body[i], armWeights[i]);
    }
}
