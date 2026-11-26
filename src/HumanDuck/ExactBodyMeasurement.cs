using System.Numerics;

namespace HumanDuck;

internal sealed record ExactBodyMeasurement(IReadOnlyDictionary<string, float>? Values, string? Unavailable,
    IReadOnlyDictionary<string, BodyMeasurementContour>? Contours = null)
{
    private static readonly Lazy<BodyMeasurementAtlas?> LocalAtlas = new(() =>
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "BodyMeasurementAtlas");
        return File.Exists(Path.Combine(folder, "index.json")) ? BodyMeasurementAtlas.Load(folder) : null;
    });

    internal static BodyMeasurementAtlas RequireAtlas() => LocalAtlas.Value ??
        throw new InvalidOperationException("当前安装缺少本机 UE 5.8 身体测量数据。");

    internal IReadOnlyDictionary<string, BodyMeasurementInterval>? CreatorRanges(float? activeHeightTargetCm, bool scaleByHeight)
    {
        if (Values?.TryGetValue("Height", out float height) != true || !float.IsFinite(height) || height <= 0)
            return null;
        try { return LocalAtlas.Value?.GetRanges(height, activeHeightTargetCm, scaleByHeight); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static ExactBodyMeasurement Read(DnaDocument head, DnaDocument body, CancellationToken token) =>
        Read(head, body, token, out _);

    internal static ExactBodyMeasurement Read(DnaDocument head, DnaDocument body, CancellationToken token,
        out (RawDnaMeasurementMesh Head, RawDnaMeasurementMesh Body)? meshes)
    {
        meshes = null;
        token.ThrowIfCancellationRequested();
        try
        {
            var atlas = LocalAtlas.Value;
            if (atlas is null)
                return new(null, "当前安装缺少本机 UE 5.8 身体测量数据。仍可使用尺寸编辑。");
            var headMesh = head.ReadMeasurementMesh();
            token.ThrowIfCancellationRequested();
            var bodyMesh = body.ReadMeasurementMesh();
            var headTopology = Topology(headMesh);
            var bodyTopology = Topology(bodyMesh);
            if (headTopology != BodyMeasurementAtlas.HeadTopology || bodyTopology != BodyMeasurementAtlas.BodyTopology)
                return new(null, "当前头身 DNA 的顶点顺序或拓扑与本机 UE 5.8 模板不符。仍可使用尺寸编辑。");
            var snapshot = atlas.MeasureWithContours(headMesh.Positions, headTopology, bodyMesh.Positions, bodyTopology, token);
            meshes = (headMesh, bodyMesh);
            return new(snapshot.Values, null, snapshot.Contours);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(null, $"UE 测量暂不可用。{error.Message}");
        }
    }

    internal static Evaluator PrepareEvaluator(
        DnaDocument head, DnaDocument body, float headTop, float collarBottom, BodyMeasurements baseline,
        CancellationToken token, (RawDnaMeasurementMesh Head, RawDnaMeasurementMesh Body)? meshes = null,
        BodyMeasurementSnapshot? snapshot = null)
    {
        token.ThrowIfCancellationRequested();
        var atlas = RequireAtlas();
        var headMesh = meshes?.Head ?? head.ReadMeasurementMesh();
        token.ThrowIfCancellationRequested();
        var bodyMesh = meshes?.Body ?? body.ReadMeasurementMesh();
        var headTopology = Topology(headMesh);
        var bodyTopology = Topology(bodyMesh);
        if (headTopology != BodyMeasurementAtlas.HeadTopology || bodyTopology != BodyMeasurementAtlas.BodyTopology)
            throw new InvalidDataException("当前头身 DNA 与本机 UE 5.8 测量模板的拓扑不符。");
        var predictor = body.CreateBodyWarpPredictor(headTop, collarBottom, bodyTopology.Vertices, token);
        if (predictor.Baseline != baseline)
        {
            predictor.Dispose();
            throw new InvalidDataException("求解器读到的基础身形与当前编辑会话不一致。请重新打开身体参数。");
        }
        return new(atlas, predictor, head, body, headMesh.Positions, bodyMesh.Positions, baseline, headTopology, bodyTopology, snapshot);
    }

    internal static Evaluator PrepareRebasedBodyEvaluator(DnaDocument head, DnaDocument body, float headTop, float collarBottom,
        Vector3[] headPositions, Vector3[] bodyPositions, BodyMeasurementSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var atlas = RequireAtlas();
        var predictor = body.CreateRebasedBodyWarpPredictor(headTop, collarBottom, bodyPositions, token);
        return new(atlas, predictor, head, body, headPositions, bodyPositions, predictor.Baseline,
            BodyMeasurementAtlas.HeadTopology, BodyMeasurementAtlas.BodyTopology, snapshot);
    }

    internal sealed class Evaluator(BodyMeasurementAtlas atlas, DnaDocument.BodyWarpPredictor predictor,
        DnaDocument head, DnaDocument body, Vector3[] headSource, Vector3[] bodySource, BodyMeasurements baseline,
        BodyDnaTopology headTopology, BodyDnaTopology bodyTopology, BodyMeasurementSnapshot? snapshot) : IDisposable
    {
        private readonly Vector3[] headPositions = new Vector3[headTopology.Vertices];
        private readonly Vector3[] bodyPositions = new Vector3[bodyTopology.Vertices];
        private DnaDocument.AcrossShoulderPredictor? shoulderPredictor;
        private DnaDocument.AcrossShoulderPredictor? neckPredictor;
        private BodyMeasurementSnapshot? sourceSnapshot = snapshot;
        private (float BaselineCm, BodyChestFrame Frame)? chestReference;
        private BodyThighFrame? thighReference;
        private BodyNeckFrame? neckReference;
        private BodyCalfFrame? calfReference;
        private BodyKneeFrame? kneeReference;
        private BodyArmFrame? forearmReference;
        private BodyArmFrame? bicepReference;
        private BodyArmFrame? wristReference;
        private BodyElbowFrame? elbowReference;
        private BodyHandFrame? handReference;
        private BodyUnderbustFrame? underbustReference;
        private BodyBustSpanFrame? bustSpanReference;
        private BodyFrontInterscyeFrame? frontInterscyeReference;
        private WardrobeJoint[]? bodySkeleton;

        internal IReadOnlyDictionary<string, float> Measure(BodyMeasurements target, CancellationToken token) =>
            Measure(target, token, null);

        internal IReadOnlyDictionary<string, float> Measure(BodyMeasurements target, CancellationToken token,
            IReadOnlyCollection<string>? names)
        {
            FillCandidate(target, 0, token);
            return atlas.Measure(headPositions, headTopology, bodyPositions, bodyTopology, token, names);
        }

        internal void FillCandidate(BodyMeasurements target, float shoulder, CancellationToken token)
        {
            predictor.Fill(target, bodyPositions, token, ChestWarp(target, token), ThighWarp(target, token), CalfWarp(target, token),
                ForearmWarp(target, token), BicepWarp(target, token), WristWarp(target, token), ElbowWarp(target, token), KneeWarp(target, token),
                HandWarp(target, token), UnderbustWarp(target, token), BustSpanWarp(target, token), FrontInterscyeWarp(target, token));
            FillHead(shoulder, RiseMeters(target), NeckWarp(target, token), token);
        }

        internal BodyShoulderApexFrame ShoulderApexFrame(CancellationToken token) => atlas.ShoulderApexFrame(SourceSnapshot(token));
        internal BodyMeasurements Baseline => baseline;

        internal ReadOnlySpan<Vector3> BodyCandidatePositions => bodyPositions;
        internal ReadOnlySpan<Vector3> HeadCandidatePositions => headPositions;
        internal ReadOnlySpan<Vector3> HeadSourcePositions => headSource;

        internal IReadOnlyDictionary<string, float> MeasureShoulderApex(BodyMeasurements target, BodyShoulderApexWarp apex,
            CancellationToken token, IReadOnlyCollection<string>? names = null)
        {
            FillShoulderApex(target, apex, token);
            return atlas.Measure(headSource, headTopology, bodyPositions, bodyTopology, token, names);
        }

        internal BodyMeasurementSnapshot MeasureShoulderApexWithContours(BodyMeasurements target, BodyShoulderApexWarp apex,
            CancellationToken token, IReadOnlyCollection<string>? names = null)
        {
            FillShoulderApex(target, apex, token);
            return atlas.MeasureWithContours(headSource, headTopology, bodyPositions, bodyTopology, token, names);
        }

        internal void FillShoulderApex(BodyMeasurements target, BodyShoulderApexWarp apex, CancellationToken token)
        {
            var chest = ChestWarp(target, token);
            var under = UnderbustWarp(target, token);
            var span = BustSpanWarp(target, token);
            var front = FrontInterscyeWarp(target, token);
            if (apex.OffsetCm == Vector2.Zero)
                predictor.Fill(target, bodyPositions, token, chest: chest, underbust: under, bustSpan: span, frontInterscye: front);
            else
                predictor.FillShoulderApex(target, bodyPositions, apex, chest, under, span, front, token);
        }

        internal float ChestBaselineCm(CancellationToken token) => SurfaceBaselineCm(BodyMeasure.Chest, token);

        internal float SurfaceBaselineCm(BodyMeasure measure, CancellationToken token)
        {
            string name = ExactBodyTargetSolver.Name(measure);
            if (!SourceSnapshot(token).Values.TryGetValue(name, out float value) || !float.IsFinite(value) || value <= 0)
                throw new InvalidDataException($"未取得 {name} 的基准读数。");
            return value;
        }

        internal (float Minimum, float Maximum) SurfaceTargetBounds(BodyMeasure measure, float original, CancellationToken token)
        {
            if (TorsoTargetBounds(measure, original, token) is { } torso)
                return torso;
            if (measure == BodyMeasure.Forearm)
                return ForearmTargetBounds(original, token);
            if (measure == BodyMeasure.Bicep)
                return (.01f, original + 2 * baseline.Height);
            if (measure == BodyMeasure.Wrist)
                return ArmCircumferenceBounds(measure, original, token);
            if (measure == BodyMeasure.Hand)
                return (.01f, original + 2 * baseline.Height);
            if (measure is BodyMeasure.Thigh or BodyMeasure.Knee or BodyMeasure.Calf or BodyMeasure.Elbow)
                return LimbSectionBounds(measure, original);
            if (measure == BodyMeasure.Neck)
                return (.01f, MathF.Max(original, original * 2));
            throw new ArgumentOutOfRangeException(nameof(measure));
        }

        private (float Minimum, float Maximum)? TorsoTargetBounds(BodyMeasure measure, float original, CancellationToken token)
        {
            switch (measure)
            {
                case BodyMeasure.Chest:
                {
                    var (_, frame) = ChestReference(token);
                    float shoulderSpan = baseline.Shoulder * .5f;
                    float upper = MathF.Max(frame.ChestHalfWidth + 2.2f, shoulderSpan);
                    return (.01f, original * upper / frame.ChestHalfWidth);
                }
                case BodyMeasure.Underbust:
                {
                    var frame = underbustReference ??= atlas.UnderbustFrame(headSource, bodySource, SourceSnapshot(token), token);
                    return (.01f, original * frame.OuterX / frame.InnerX);
                }
                case BodyMeasure.BustSpan:
                {
                    var frame = bustSpanReference ??= atlas.BustSpanFrame(SourceSnapshot(token));
                    float travel = frame.PositiveX.X - frame.NegativeX.X;
                    return (.01f, original + travel);
                }
                case BodyMeasure.FrontInterscye:
                {
                    var frame = frontInterscyeReference ??= atlas.FrontInterscyeFrame(bodySource, SourceSnapshot(token));
                    float travel = frame.PositiveX.X - frame.NegativeX.X;
                    return (.01f, original + travel);
                }
                default:
                    return null;
            }
        }

        internal BodyChestWarp? ChestWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Chest == 0)
                return null;
            var (original, frame) = ChestReference(token);
            float scale = (target.Chest - original) / original;
            return scale == 0 ? null : new(frame, scale);
        }

        internal BodyThighWarp? ThighWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Thigh == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Thigh, target.Thigh, token);
            return scale == 0 ? null : new(ThighReference(token), scale);
        }

        internal BodyNeckWarp? NeckWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Neck == 0)
                return null;
            float original = SurfaceBaselineCm(BodyMeasure.Neck, token);
            float scale = (target.Neck - original) / original;
            return scale == 0 ? null : new(NeckReference(token), scale);
        }

        internal BodyCalfWarp? CalfWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Calf == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Calf, target.Calf, token);
            return scale == 0 ? null : new(CalfReference(token), scale);
        }

        internal BodyKneeWarp? KneeWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Knee == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Knee, target.Knee, token);
            return scale == 0 ? null : new(kneeReference ??= KneeReference(token), scale);
        }

        internal BodyForearmWarp? ForearmWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Forearm == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Forearm, target.Forearm, token);
            if (scale == 0)
                return null;
            var frame = forearmReference ??= ArmFrame(BodyMeasure.Forearm, token);
            return new(frame, scale);
        }

        internal (float Minimum, float Maximum) ForearmTargetBounds(float original, CancellationToken token) =>
            ArmCircumferenceBounds(BodyMeasure.Forearm, original, token);

        private (float Minimum, float Maximum) ArmCircumferenceBounds(BodyMeasure measure, float original, CancellationToken token)
        {
            var frame = measure switch
            {
                BodyMeasure.Wrist => wristReference ??= ArmFrame(measure, token),
                _ => forearmReference ??= ArmFrame(measure, token)
            };
            // The tighter side sets the candidate interval. The native warp checks both sections.
            float left = RadialRoom("l", frame.Left);
            float right = RadialRoom("r", frame.Right);
            return (.01f, original * MathF.Min(left, right));

            float RadialRoom(string side, BodyArmBand band)
            {
                if (measure == BodyMeasure.Wrist)
                    return (5f - .65f) / band.FullRadius;
                return (.48f * BoneLengthCm("lowerarm", "hand", side) - 1.5f) / band.FullRadius;
            }
        }

        private (float Minimum, float Maximum) LimbSectionBounds(BodyMeasure measure, float original)
        {
            var joints = measure switch
            {
                BodyMeasure.Thigh => ("thigh", "calf"),
                BodyMeasure.Calf or BodyMeasure.Knee => ("calf", "foot"),
                BodyMeasure.Elbow => ("lowerarm", "hand"),
                _ => throw new ArgumentOutOfRangeException(nameof(measure))
            };
            // A section radius on the scale of its supporting segment is already
            // well outside normal shape. The sampled mesh determines reachable values.
            float segment = MathF.Min(BoneLengthCm(joints.Item1, joints.Item2, "l"),
                BoneLengthCm(joints.Item1, joints.Item2, "r"));
            return (.01f, original + 2 * MathF.PI * segment);
        }

        private float BoneLengthCm(string from, string to, string side)
        {
            return 100 * Vector3.Distance(Joint(from + "_" + side), Joint(to + "_" + side));
            Vector3 Joint(string name)
            {
                var joint = BodySkeleton().FirstOrDefault(joint => joint.Name == name) ??
                    throw new InvalidDataException($"当前身体 DNA 缺少 {name} 关节。");
                return new(joint.NeutralWorld[12], joint.NeutralWorld[13], joint.NeutralWorld[14]);
            }
        }

        internal BodyBicepWarp? BicepWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Bicep == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Bicep, target.Bicep, token);
            if (scale == 0)
                return null;
            var frame = bicepReference ??= ArmFrame(BodyMeasure.Bicep, token);
            return new(frame, scale);
        }

        internal IReadOnlyDictionary<string, float> MeasureRebasedBicep(BodyMeasurements target, BodyBicepProfile profile,
            CancellationToken token, IReadOnlyCollection<string> names)
        {
            predictor.FillRebasedBicep(target, bodyPositions, BicepWarp(target, token), profile, token);
            return atlas.Measure(headSource, headTopology, bodyPositions, bodyTopology, token, names);
        }

        internal BodyWristWarp? WristWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Wrist == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Wrist, target.Wrist, token);
            if (scale == 0)
                return null;
            var frame = wristReference ??= ArmFrame(BodyMeasure.Wrist, token);
            return new(frame, scale);
        }

        internal BodyElbowWarp? ElbowWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Elbow == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Elbow, target.Elbow, token);
            if (scale == 0)
                return null;
            var frame = elbowReference ??= atlas.ElbowFrame(headSource, bodySource, SourceSnapshot(token), BodySkeleton(),
                bicepReference ??= ArmFrame(BodyMeasure.Bicep, token), forearmReference ??= ArmFrame(BodyMeasure.Forearm, token),
                wristReference ??= ArmFrame(BodyMeasure.Wrist, token), token);
            return new(frame, scale);
        }

        internal BodyHandWarp? HandWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Hand == 0)
                return null;
            float scale = LimbScale(BodyMeasure.Hand, target.Hand, token);
            if (scale == 0)
                return null;
            var frame = handReference ??= atlas.HandFrame(bodySource, SourceSnapshot(token), BodySkeleton(),
                wristReference ??= ArmFrame(BodyMeasure.Wrist, token));
            return new(frame, scale);
        }

        internal BodyUnderbustWarp? UnderbustWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.Underbust == 0)
                return null;
            float original = SurfaceBaselineCm(BodyMeasure.Underbust, token);
            float scale = (target.Underbust - original) / original;
            return scale == 0 ? null : new(underbustReference ??= atlas.UnderbustFrame(headSource, bodySource, SourceSnapshot(token), token), scale);
        }

        internal BodyBustSpanWarp? BustSpanWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.BustSpan == 0)
                return null;
            float offset = (target.BustSpan - SurfaceBaselineCm(BodyMeasure.BustSpan, token)) * .5f;
            return offset == 0 ? null : new(bustSpanReference ??= atlas.BustSpanFrame(SourceSnapshot(token)), offset);
        }

        internal BodyFrontInterscyeWarp? FrontInterscyeWarp(BodyMeasurements target, CancellationToken token)
        {
            if (target.FrontInterscye == 0)
                return null;
            float offset = (target.FrontInterscye - SurfaceBaselineCm(BodyMeasure.FrontInterscye, token)) * .5f;
            return offset == 0 ? null : new(frontInterscyeReference ??= atlas.FrontInterscyeFrame(bodySource, SourceSnapshot(token)), offset);
        }

        private BodyArmFrame ArmFrame(BodyMeasure measure, CancellationToken token) =>
            atlas.ArmFrame(measure, headSource, bodySource, SourceSnapshot(token), BodySkeleton(), token);

        private WardrobeJoint[] BodySkeleton() => bodySkeleton ??= body.ReadWardrobeSkeleton();

        private float LimbScale(BodyMeasure measure, float target, CancellationToken token)
        {
            float original = SurfaceBaselineCm(measure, token);
            return (target - original) / original;
        }

        private BodyMeasurementSnapshot SourceSnapshot(CancellationToken token) => sourceSnapshot ??=
            atlas.MeasureWithContours(headSource, headTopology, bodySource, bodyTopology, token);

        private (float BaselineCm, BodyChestFrame Frame) ChestReference(CancellationToken token)
        {
            if (chestReference is { } reference)
                return reference;
            var snapshot = SourceSnapshot(token);
            if (!snapshot.Contours.TryGetValue("Chest", out var chest) || chest.Points.Length < 3 ||
                !snapshot.Contours.TryGetValue("Waist", out var waist) || waist.Points.Length < 3 ||
                !snapshot.Contours.TryGetValue("Shoulder Height", out var shoulder) || shoulder.Points.Length < 2)
                throw new InvalidDataException("当前人物缺少建立胸围形变所需的测量线。");

            var (chestMin, chestMax) = Bounds(chest.Points);
            var (waistMin, waistMax) = Bounds(waist.Points);
            Vector3 center = (chestMin + chestMax) * .5f;
            // The native body profile uses right/up/front coordinates, while the atlas uses authored left/up/front.
            var frame = new BodyChestFrame(-center.X, center.Z, waist.Points[0].Y, chest.Points[0].Y,
                shoulder.Points.Max(point => point.Y), (waistMax.X - waistMin.X) * .5f, (chestMax.X - chestMin.X) * .5f);
            reference = (ChestBaselineCm(token), frame);
            chestReference = reference;
            return reference;

            static (Vector3 Minimum, Vector3 Maximum) Bounds(ReadOnlySpan<Vector3> points)
            {
                var minimum = points[0];
                var maximum = points[0];
                foreach (var point in points[1..])
                {
                    minimum = Vector3.Min(minimum, point);
                    maximum = Vector3.Max(maximum, point);
                }
                return (minimum, maximum);
            }
        }

        private BodyThighFrame ThighReference(CancellationToken token)
        {
            if (thighReference is { } reference)
                return reference;
            var contours = SourceSnapshot(token).Contours;
            float thigh = contours["Thigh"].Points[0].Y;
            float knee = contours["Knee"].Points[0].Y;
            float crotch = contours["Inseam"].Points.Max(point => point.Y);
            float lower = knee + (thigh - knee) * .18f;
            float upper = thigh + (crotch - thigh) * .70f;
            if (!(knee < lower && lower < thigh && thigh < upper && upper < crotch))
                throw new InvalidDataException("当前人物的膝盖、裆部和大腿围测量线无法确定大腿形变范围。");
            var (middleX, lowerSection, middleSection, upperSection) = LegSections(lower, thigh, upper, token);
            reference = new(lower, thigh, upper, middleX, lowerSection, middleSection, upperSection);
            thighReference = reference;
            return reference;
        }

        private BodyCalfFrame CalfReference(CancellationToken token)
        {
            if (calfReference is { } reference)
                return reference;
            var contours = SourceSnapshot(token).Contours;
            float calf = contours["Calf"].Points[0].Y;
            float knee = contours["Knee"].Points[0].Y;
            float distance = knee - calf;
            float lower = calf - distance * .60f;
            float upper = calf + distance * .45f;
            float floor = bodySource.Min(point => point.Y);
            if (!(floor < lower && lower < calf && calf < upper && upper < knee))
                throw new InvalidDataException("当前人物的膝围和小腿围测量线无法确定小腿形变范围。");
            var (middleX, lowerSection, middleSection, upperSection) = LegSections(lower, calf, upper, token);
            reference = new(lower, calf, upper, middleX, lowerSection, middleSection, upperSection);
            calfReference = reference;
            return reference;
        }

        private (float MidX, BodyLegSection Lower, BodyLegSection Middle, BodyLegSection Upper)
            LegSections(float lower, float middle, float upper, CancellationToken token)
        {
            float middleX = LegMidX(token);
            var centers = atlas.LegSectionCenters(headSource, bodySource, [lower, middle, upper], middleX, token);
            return (-middleX, Section(centers[0]), Section(centers[1]), Section(centers[2]));

            static BodyLegSection Section((Vector3 Left, Vector3 Right) centers) =>
                new(-centers.Left.X, centers.Left.Z, -centers.Right.X, centers.Right.Z);
        }

        private BodyKneeFrame KneeReference(CancellationToken token)
        {
            const float below = 2.8f, above = 2.2f;
            var contours = SourceSnapshot(token).Contours;
            float knee = contours["Knee"].Points[0].Y;
            float calf = contours["Calf"].Points[0].Y;
            float thigh = contours["Thigh"].Points[0].Y;
            float calfUpper = calf + (knee - calf) * .45f;
            float thighLower = knee + (thigh - knee) * .18f;
            float leftPivot = JointY("calf_l"), rightPivot = JointY("calf_r");
            float rightKnee = knee + rightPivot - leftPivot;
            float lowerLeft = knee - below, upperLeft = knee + above;
            float lowerRight = rightKnee - below, upperRight = rightKnee + above;
            if (!(MathF.Abs(knee - leftPivot) <= 1.5f && MathF.Abs(rightKnee - rightPivot) <= 1.5f &&
                MathF.Min(lowerLeft, lowerRight) - calfUpper >= .10f && thighLower - MathF.Max(upperLeft, upperRight) >= .10f))
                throw new InvalidDataException("膝围形变带超出膝关节范围，或与大腿围和小腿围形变范围重叠。");

            float middleX = LegMidX(token);
            var centers = atlas.LegSectionCenters(headSource, bodySource,
                [lowerLeft, knee, upperLeft, lowerRight, rightKnee, upperRight], middleX, token);
            return new(new(Canonical(centers[0].Left), Canonical(centers[1].Left), Canonical(centers[2].Left)),
                new(Canonical(centers[3].Right), Canonical(centers[4].Right), Canonical(centers[5].Right)),
                -middleX, calfUpper, thighLower);

            float JointY(string name)
            {
                var joint = BodySkeleton().FirstOrDefault(joint => joint.Name == name) ??
                    throw new InvalidDataException($"当前身体 DNA 缺少 {name} 关节。");
                return 100 * joint.NeutralWorld[13];
            }

            static Vector3 Canonical(Vector3 point) => point with { X = -point.X };
        }

        private float LegMidX(CancellationToken token)
        {
            var hip = SourceSnapshot(token).Contours["Hip"].Points;
            return (hip.Min(point => point.X) + hip.Max(point => point.X)) * .5f;
        }

        private BodyNeckFrame NeckReference(CancellationToken token)
        {
            if (neckReference is { } reference)
                return reference;
            var neck = SourceSnapshot(token).Contours["Neck"].Points;
            var definition = atlas.Contours.Single(contour => contour.Name == "Neck");
            var jaw = head.ReadWardrobeSkeleton().FirstOrDefault(joint => joint.Name == "FACIAL_C_Jaw");
            if (neck.Length < 3 || definition.Vertices.IsEmpty ||
                (uint)definition.Vertices.Span[0] >= (uint)headSource.Length || jaw is null ||
                !float.IsFinite(jaw.NeutralWorld[13]))
                throw new InvalidDataException("当前头部缺少建立颈围形变所需的测量线或下颌绑定。");

            Vector3 normal = Vector3.Normalize(definition.Normal);
            Vector3 anchor = headSource[definition.Vertices.Span[0]];
            Vector3 center = Vector3.Zero;
            foreach (var point in neck)
                center += point;
            center /= neck.Length;
            center -= Vector3.Dot(center - anchor, normal) * normal;
            float maxY = neck.Max(point => point.Y);
            float upper = MathF.Min(maxY + 2.2f, jaw.NeutralWorld[13] * 100 - .5f);
            float fadeStart = MathF.Min(upper - 1, maxY);
            reference = new(-center.X, center.Y, center.Z, -normal.X, normal.Y, normal.Z, fadeStart, upper);
            neckReference = reference;
            return reference;
        }

        internal float SolveAcrossShoulder(BodyMeasurements target, float desired, CancellationToken token)
        {
            string name = ExactBodyTargetSolver.Name(BodyMeasure.Shoulder);
            string[] names = [name];
            float current = Measure(target, token, names)[name];
            float rise = RiseMeters(target);
            var neck = NeckWarp(target, token);
            return ExactBodyTargetSolver.SolveAcrossShoulder(desired, current, offset =>
            {
                FillHead(offset, rise, neck, token);
                return atlas.Measure(headPositions, headTopology, bodyPositions, bodyTopology, token, names)[name];
            }, token);
        }

        private void FillHead(float shoulder, float riseMeters, BodyNeckWarp? neck, CancellationToken token)
        {
            if (neck is { } warp)
            {
                var field = neckPredictor ??= head.CreateAcrossShoulderPredictor(headTopology.Vertices, token, warp.Frame);
                field.Fill(shoulder, riseMeters, headPositions, token, warp.Scale);
            }
            else if (shoulder != 0)
            {
                var field = shoulderPredictor ??= head.CreateAcrossShoulderPredictor(headTopology.Vertices, token);
                field.Fill(shoulder, riseMeters, headPositions, token);
            }
            else
            {
                Vector3 rise = Vector3.UnitY * (riseMeters * 100);
                for (int i = 0; i < headPositions.Length; i++)
                    headPositions[i] = headSource[i] + rise;
            }
        }

        private float RiseMeters(BodyMeasurements target) => (target.Height - baseline.Height) / 100;

        public void Dispose()
        {
            predictor.Dispose();
            shoulderPredictor?.Dispose();
            neckPredictor?.Dispose();
        }
    }

    private static BodyDnaTopology Topology(RawDnaMeasurementMesh mesh) =>
        new(mesh.Positions.Length, checked((int)mesh.PolygonCount), mesh.TopologySignature);
}
