using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal readonly record struct FaceContourCurveError(string Name, int Vertices, float BeforePixels, float AfterPixels);
internal sealed record FaceContourSolveResult(DnaDocument Head, Scene Neutral, float AcceptedScale,
    FaceContourCurveError[] Curves, float ProtectedMotionMm, FaceContourCurveError[]? Eyelids = null,
    FaceContourCurveError[]? LowerEyelids = null, AutomaticNoseFit? Nose = null, AutomaticNostrilFit? Nostrils = null,
    bool NoseOccluded = false);

internal static partial class FaceContourSolver
{
    private const int RawVertexCount = 24_049;
    private const float SupportRadius = .012f;
    private const float MaximumDisplacement = .007f;
    private static readonly FitCheckPose[] CheckExpressions = [FitCheckPose.Blink, FitCheckPose.Jaw, FitCheckPose.Smile];

    private sealed record CurvePath(ContourDraft.Curve Curve, int[] Vertices, Vector2[] Pixels, Vector2[] Deltas);
    private sealed record Plan(Vector3[] Raw, int?[] RenderToRaw, MeshPart Skin, Matrix4x4 Projection,
        CurvePath[] Targets, int[] Pins, int[] ManualPins, FaceContourConstraint[] Constraints, CurvePath[]? AutomaticWitness = null,
        AutomaticEyePath[]? AutomaticEyes = null, bool LowerEyelids = false, bool AutomaticNose = false);
    private sealed record RawTopology(Vector3[] Raw, int?[] Map, MeshPart Skin, HashSet<(int, int)> Edges, HashSet<int> ManualPins);

    internal static bool Supports(string name) => name.StartsWith("crv_eyelid_", StringComparison.Ordinal) ||
        name.StartsWith("crv_lip_upper_outer_", StringComparison.Ordinal) || name.StartsWith("crv_lip_lower_outer_", StringComparison.Ordinal) ||
        name.StartsWith("crv_lip_philtrum_", StringComparison.Ordinal);

    internal static string? FindInstalledConfig(string? configuredEditor) =>
        UnrealIdentityImport.FindLocalEditor(configuredEditor) is { } editor &&
        Path.GetFullPath("../../Plugins/MetaHuman/MetaHumanAnimator/Content/MeshFitting/Template/curves_config.json",
            Path.GetDirectoryName(editor)!) is { } config && File.Exists(config) ? config : null;

    internal static FaceContourSolveResult Solve(DnaDocument current, WholeCharacter? whole, FitComparison fit,
        string installedCurveConfig, string output, CancellationToken token, IProgress<ImportProgress>? progress = null,
        IReadOnlyCollection<FitAnchor>? manualAnchors = null) =>
        SolveCore(current, whole, fit, installedCurveConfig, output, token, progress, manualAnchors, automatic: false);

    private static FaceContourSolveResult SolveCore(DnaDocument current, WholeCharacter? whole, FitComparison fit,
        string installedCurveConfig, string output, CancellationToken token, IProgress<ImportProgress>? progress,
        IReadOnlyCollection<FitAnchor>? manualAnchors, bool automatic)
    {
        token.ThrowIfCancellationRequested();
        if (current.GlobalFitSculptRecipe is not null)
            throw new InvalidDataException("当前头部有可重放的局部雕刻。请保留此人物后，另用没有雕刻配方的拟合版本求解曲线。");
        if (fit.FaceTracking is not { Version: 1 or 2, SourceSha256.Length: 64 } tracking || !tracking.Frame.IsValid ||
            (automatic ? tracking.AutomaticHeadSolved || tracking.AppliedEdits is not null : tracking.Edits is null) ||
            !tracking.SourceSha256.Equals(FitProject.HashFile(fit.SourceFile, token), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("面部曲线草稿与当前源 GLB 或取景不匹配。");

        string destination = Path.GetFullPath(output);
        string[] inputs = whole?.Review is { } review
            ? [fit.SourceFile, review.SourceFile, .. (review.BodySourceFile is { } bodySource ? new[] { bodySource } : [])]
            : [fit.SourceFile];
        if (current.IsInputPath(destination) || whole?.Body.IsInputPath(destination) == true ||
            inputs.Append(installedCurveConfig).Any(path => Path.GetFullPath(path).Equals(destination, StringComparison.OrdinalIgnoreCase)) ||
            File.Exists(destination) && new FileInfo(destination).Length != 0)
            throw new IOException("请选择新的曲线求解临时文件，原始人物、模板和来源会保留。");

        progress?.Report(new(2, "核对追踪画面、曲线和当前绑定"));
        var before = current.EvaluateNeutralWithoutWardrobe();
        var active = current;
        string? placementPath = null;
        DnaDocument? placed = null;
        bool installed = false;
        DnaDocument? edited = null;
        try
        {
            Plan plan;
            AutomaticRegistration? registration = null;
            if (automatic)
            {
                registration = PrepareAutomatic(current, before, fit.Source, tracking, installedCurveConfig, manualAnchors, token);
                bool standaloneSource = whole is null && (fit.Source.Maximum - fit.Source.Minimum).Y <= .75f;
                if (standaloneSource && registration.Topology.ManualPins.Count == 0 && registration.Translation.LengthSquared() > .00000025f)
                {
                    placementPath = Path.Combine(Path.GetDirectoryName(destination)!, $".humanduck-align-{Guid.NewGuid():N}.tmp");
                    current.PlaceHead(placementPath, 1, registration.Translation, token, new PlacementProgress(progress));
                    placed = current.OpenEditedHead(placementPath);
                    ValidatePlacement(current, placed, registration.Translation, token);
                    active = placed;
                    before = active.EvaluateNeutralWithoutWardrobe();
                }
                var topology = placed is null ? registration.Topology : ReadTopology(placed, before, manualAnchors, token);
                plan = BuildAutomaticPlan(topology, registration, token);
            }
            else
                plan = Prepare(current, before, tracking, installedCurveConfig, manualAnchors, token);

            var oldExpressions = CheckExpressions.Select(expression => EvaluateExpression(active, whole, expression, token)).ToArray();
            float[] oldCollars = whole is null ? [] : MeasureCollars(active, whole, token);
            var nativeProgress = progress is null ? null : new ProgressRange(progress);
            float maximum = 1;
            while (maximum >= (automatic ? .045f : .32f))
            {
                string candidatePath = Path.Combine(Path.GetDirectoryName(destination)!, $".humanduck-contour-{Guid.NewGuid():N}.tmp");
                try
                {
                    float accepted = active.WriteFaceContourCandidate(candidatePath, plan.Constraints, maximum, token, nativeProgress);
                    if (!(accepted is > 0 and <= 1))
                        throw new InvalidDataException("曲线求解返回无效的位移幅度。");
                    progress?.Report(new(86, "重开头部 DNA 并核对表情与接缝"));
                    var validation = ValidateCandidate(candidatePath, active, before, whole, plan, oldExpressions, oldCollars, token);
                    if (!validation.Passed)
                    {
                        maximum = accepted * (automatic ? .75f : .8f);
                        continue;
                    }

                    var eyes = registration is null ? null : TryFitAutomaticEyelids(candidatePath, whole, registration,
                        manualAnchors, token, progress);
                    var lower = registration is null ? null : TryFitAutomaticLowerEyelids(candidatePath, whole, registration,
                        manualAnchors, token, progress);
                    var (nose, nostrils, noseOccluded) = registration is null ? default : FitNose(candidatePath, candidatePath);
                    float protectedMotion = Math.Max(Math.Max(validation.PinMm, Math.Max(nose?.PinMm ?? 0, nostrils?.PinMm ?? 0)),
                        Math.Max(eyes?.PinMm ?? 0, lower?.PinMm ?? 0));
                    return Install(candidatePath, accepted, validation.Curves, protectedMotion, eyes?.Curves, lower?.Curves, nose, nostrils,
                        noseOccluded);
                }
                catch (InvalidDataException error) when (automatic && error.Message.Contains("would flip or collapse", StringComparison.Ordinal))
                {
                    maximum *= .75f;
                }
                finally { DnaDocument.DeleteScratch(candidatePath); }
            }
            const string noConvergence = "曲线无法在保留旧点、闭合内唇、表情和头颈接缝的范围内收敛。请减小移动后重试。";
            if (automatic)
                throw new AutomaticCurveFitRejectedException(noConvergence);
            throw new InvalidDataException(noConvergence);
        }
        catch (AutomaticCurveFitRejectedException rejected)
        {
            // The mesh-derived nose can be reliable even when the projected contours disagree.
            string candidatePath = Path.Combine(Path.GetDirectoryName(destination)!, $".humanduck-contour-{Guid.NewGuid():N}.tmp");
            try
            {
                var (nose, nostrils, noseOccluded) = FitNose(current.Source, candidatePath);
                if (nose is null && nostrils is null)
                    throw new InvalidDataException(noseOccluded ? $"{NoseOcclusionMessage}。{rejected.Message}" : rejected.Message, rejected);
                return Install(candidatePath, 1, [], Math.Max(nose?.PinMm ?? 0, nostrils?.PinMm ?? 0), null, null, nose, nostrils,
                    noseOccluded);
            }
            finally { DnaDocument.DeleteScratch(candidatePath); }
        }
        finally
        {
            edited?.Dispose();
            placed?.Dispose();
            if (placementPath is not null)
                DnaDocument.DeleteScratch(placementPath);
            if (installed)
                DnaDocument.DeleteScratch(destination);
        }

        (AutomaticNoseFit? Depth, AutomaticNostrilFit? Nostrils, bool Occluded) FitNose(string input, string output)
        {
            using (var head = DnaDocument.Open(input))
                if (HasNoseSourceOcclusion(head, fit.Source, token))
                    return (null, null, true);
            var depth = TryFitAutomaticNose(input, output, whole, fit.Source, manualAnchors, token, progress);
            var nostrils = TryFitAutomaticNostrils(depth.HasValue ? output : input, output, whole, fit.Source,
                installedCurveConfig, manualAnchors, token, progress);
            return (depth, nostrils, false);
        }

        FaceContourSolveResult Install(string candidatePath, float accepted, FaceContourCurveError[] curves, float protectedMotion,
            FaceContourCurveError[]? eyes, FaceContourCurveError[]? lower, AutomaticNoseFit? nose, AutomaticNostrilFit? nostrils,
            bool noseOccluded)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(destination) && new FileInfo(destination).Length != 0)
                throw new IOException("曲线求解输出路径已被使用。");
            File.Move(candidatePath, destination, overwrite: true);
            installed = true;
            edited = current.OpenEditedHead(destination, inputs);
            var preview = edited.Evaluate(edited.NeutralControls());
            token.ThrowIfCancellationRequested();
            var result = new FaceContourSolveResult(edited, preview, accepted, curves, protectedMotion, eyes, lower, nose, nostrils, noseOccluded);
            progress?.Report(new(94, "已核对 DNA 拓扑、表情和接缝"));
            edited = null;
            installed = false;
            return result;
        }
    }

    private static RawTopology ReadTopology(DnaDocument current, Scene neutral,
        IReadOnlyCollection<FitAnchor>? manualAnchors, CancellationToken token)
    {
        var skin = neutral.Parts.SingleOrDefault(part => part.Node == "head_lod0_mesh") ??
            throw new InvalidDataException("当前 DNA 缺少完整的 LOD0 头部皮肤。");
        var map = new int?[neutral.Vertices.Length];
        var raw = new Vector3[RawVertexCount];
        var seen = new bool[RawVertexCount];
        for (int i = 0; i < map.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if ((map[i] = current.TryGetHeadRawVertexIndex(i)) is not { } id)
                continue;
            var point = neutral.Vertices[i].Position;
            if ((uint)id >= RawVertexCount || !float.IsFinite(point.LengthSquared()) || seen[id] && raw[id] != point)
                throw new InvalidDataException("当前头部的原始顶点拓扑与曲线不匹配。");
            raw[id] = point;
            seen[id] = true;
        }
        if (seen.Any(value => !value))
            throw new InvalidDataException("当前 DNA 需要 24,049 个 MetaHuman 5.8 头部顶点。");

        var edges = new HashSet<(int, int)>();
        for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i += 3)
        {
            int a = RawId(i), b = RawId(i + 1), c = RawId(i + 2);
            edges.Add(Edge(a, b));
            edges.Add(Edge(b, c));
            edges.Add(Edge(c, a));
        }
        var oldPins = new HashSet<int>();
        foreach (var anchor in manualAnchors ?? [])
        {
            int triangle = anchor.Fitted.Triangle;
            if (triangle < skin.FirstIndex || triangle > skin.FirstIndex + skin.IndexCount - 3 ||
                (triangle - skin.FirstIndex) % 3 != 0)
                throw new InvalidDataException("旧手动点和当前头部三角面不匹配。");
            for (int i = triangle; i < triangle + 3; i++)
                oldPins.Add(RawId(i));
        }
        return new(raw, map, skin, edges, oldPins);

        int RawId(int index) => map[neutral.Indices[index]] ?? throw new InvalidDataException("头部三角面缺少原始顶点编号。");
    }

    private static Plan Prepare(DnaDocument current, Scene neutral, FaceTrackingArchive tracking,
        string config, IReadOnlyCollection<FitAnchor>? manualAnchors, CancellationToken token)
    {
        var draft = tracking.CreateDraft();
        var applied = tracking.CreateDraft(applied: true);
        var visibleEndpoints = draft.Curves.Where(curve => curve.Visible)
            .SelectMany(curve => new[] { curve.Start, curve.End }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var hiddenEndpoints = draft.Curves.Where(curve => !curve.Visible)
            .SelectMany(curve => new[] { curve.Start, curve.End }).OfType<string>();
        if (hiddenEndpoints.Any(name => visibleEndpoints.Contains(name) &&
            Vector2.Distance(draft.SharedOffsets.GetValueOrDefault(name), applied.SharedOffsets.GetValueOrDefault(name)) >=
                ContourDraft.MinimumPixelOffset))
            throw new InvalidDataException("调整了共享端点。请先显示连接该端点的全部曲线，再应用修正。");
        var projection = tracking.Frame.Camera.Matrix(FaceTrackingFrame.ImageSize);
        if (!Matrix4x4.Invert(projection, out var inverse))
            throw new InvalidDataException("追踪相机不能投影到当前头部。");
        var (raw, map, skin, edges, oldPins) = ReadTopology(current, neutral, manualAnchors, token);

        var paths = ReadPaths(config);
        float directSides = SideError(false), swappedSides = SideError(true);
        bool swapped = swappedSides < directSides;
        if (!(MathF.Min(directSides, swappedSides) < 120 && MathF.Min(directSides, swappedSides) < .45f * MathF.Max(directSides, swappedSides)))
            throw new InvalidDataException("当前取景无法可靠判定左右曲线。请用无遮挡的正面源重新追踪。");

        var targets = new List<CurvePath>();
        var boundary = new HashSet<int>();
        var pins = new HashSet<int>(oldPins);
        foreach (var (curve, previous) in draft.Curves.Zip(applied.Curves))
        {
            token.ThrowIfCancellationRequested();
            int[] ids = paths[swapped ? Opposite(curve.Name) : curve.Name];
            boundary.UnionWith(ids);
            if (IsInnerLip(curve.Name))
                pins.UnionWith(ids);
            if (!curve.Visible || !ContourDraft.HasGeometryChange(curve, draft.SharedOffsets, previous, applied.SharedOffsets))
                continue;
            if (!Supports(curve.Name))
                throw new InvalidDataException($"当前可修正眼睑、上下唇外缘和唇峰。请撤销或隐藏「{FaceTrackingLayout.Curves.First(item => item.Name == curve.Name).Label}」的调整。");

            var pixels = ids.Select(id => Project(raw[id], projection)).ToArray();
            float direct = EndpointError(curve, pixels[0], pixels[^1]);
            float reverse = EndpointError(curve, pixels[^1], pixels[0]);
            if (pixels.Any(point => !FaceTrackingFrame.InImage(point)) || !(direct < reverse && direct < 45) ||
                ids.Zip(ids.Skip(1)).Any(pair => !edges.Contains(Edge(pair.First, pair.Second))))
                throw new InvalidDataException($"{curve.Name} 的端点、方向或头部边序无法匹配。");
            var arc = Arc(pixels, curve.Length);
            if (!(Rms(pixels.Zip(arc).Select(pair => Vector2.Distance(pair.First, curve.Source(pair.Second)))) < 18))
                throw new InvalidDataException($"{curve.Name} 的追踪线离当前头部过远。请核对源 GLB 和取景。");
            var offsets = arc.Select(at => curve.At(at, draft.SharedOffsets) - previous.At(at, applied.SharedOffsets)).ToArray();
            if (pixels.Zip(offsets).Any(pair => !FaceTrackingFrame.InImage(pair.First + pair.Second)))
                throw new InvalidDataException($"{curve.Name} 的目标移出了追踪画面。");
            targets.Add(new(curve, ids, pixels, offsets));
        }

        var movements = new Dictionary<int, Vector3>();
        foreach (var target in targets)
            for (int i = 0; i < target.Vertices.Length; i++)
            {
                int id = target.Vertices[i];
                var offset = target.Deltas[i];
                if (offset.Length() < ContourDraft.MinimumPixelOffset)
                    continue;
                if (pins.Contains(id))
                    throw new InvalidDataException("曲线移动与闭合内唇或旧手动点重叠，请先缩小范围。");
                var movement = UnprojectOffset(raw[id], offset, projection, inverse) - raw[id];
                if (!(movement.Length() <= MaximumDisplacement))
                    throw new InvalidDataException("曲线请求超过 7 mm，请减小移动范围。");
                if (movements.TryGetValue(id, out var known) && !(Vector3.Distance(known, movement) <= .0001f))
                    throw new InvalidDataException("共享端点的移动不一致，请重新拖动连接点。");
                movements[id] = movement;
            }
        if (movements.Count < 3)
            throw new InvalidDataException("请先移动可求解曲线的多个采样点。");

        var movingIds = movements.Keys.ToArray();
        foreach (int id in boundary)
            if (!movements.ContainsKey(id) && movingIds.Any(other => Vector3.DistanceSquared(raw[id], raw[other]) < SupportRadius * SupportRadius))
                pins.Add(id);
        var constraints = movements.Select(pair => new FaceContourConstraint(pair.Key, pair.Value))
            .Concat(pins.Select(id => new FaceContourConstraint(id, Vector3.Zero))).ToArray();
        if (constraints.Length is < 9 or > 512)
            throw new InvalidDataException("当前曲线的求解范围过大或采样不足。");
        return new(raw, map, skin, projection, [.. targets], [.. pins], [.. oldPins], constraints);

        float SideError(bool swap) => draft.Curves.Take(4).Sum(curve =>
        {
            var ids = paths[swap ? Opposite(curve.Name) : curve.Name];
            return EndpointError(curve, Project(raw[ids[0]], projection), Project(raw[ids[^1]], projection));
        });
    }

    private static Dictionary<string, int[]> ReadPaths(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is < 2 or > 1024 * 1024)
                throw new InvalidDataException("本机曲线定义大小无效。");
            using var json = JsonDocument.Parse(stream, new() { MaxDepth = 12 });
            var definitions = json.RootElement.GetProperty("data");
            return FaceTrackingLayout.Curves.ToDictionary(curve => curve.Name, curve =>
            {
                var definition = definitions.GetProperty(curve.Name);
                int[] ids = definition.GetProperty("vIDs").EnumerateArray().Select(id => id.GetInt32()).ToArray();
                if (ids.Length is < 3 or > 128 || ids.Any(id => (uint)id >= RawVertexCount) ||
                    !IsInnerLip(curve.Name) && (ids[0] != Endpoint("start") || ids[^1] != Endpoint("end")))
                    throw new InvalidDataException($"本机 MetaHuman 曲线 {curve.Name} 的顶点或端点无效。");
                return ids;

                int Endpoint(string name) => definitions.GetProperty(definition.GetProperty(name).GetString()!).GetProperty("vID").GetInt32();
            }, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("无法读取本机 MetaHuman 5.8 头部曲线定义。", error);
        }
    }

    private static (bool Passed, FaceContourCurveError[] Curves, float PinMm) ValidateCandidate(string path, DnaDocument current,
        Scene before, WholeCharacter? whole, Plan plan, (Scene Face, float Gap)[] oldExpressions, float[] oldCollars, CancellationToken token)
    {
        using var edited = DnaDocument.Open(path);
        var neutral = edited.EvaluateNeutralWithoutWardrobe();
        return ValidateCandidate(edited, neutral, current, before, whole, plan, oldExpressions, oldCollars, token);
    }

    private static (bool Passed, FaceContourCurveError[] Curves, float PinMm) ValidateCandidate(DnaDocument edited, Scene neutral,
        DnaDocument current, Scene before, WholeCharacter? whole, Plan plan, (Scene Face, float Gap)[] oldExpressions,
        float[] oldCollars, CancellationToken token)
    {
        if (!current.Metadata.Controls.SequenceEqual(edited.Metadata.Controls) || !before.Indices.SequenceEqual(neutral.Indices) ||
            before.Vertices.Length != neutral.Vertices.Length || !SameRig(before.FaceRig, neutral.FaceRig))
            throw new InvalidDataException("重开的候选 DNA 改变了拓扑或面部绑定。");

        var raw = new Vector3[RawVertexCount];
        for (int i = 0; i < plan.RenderToRaw.Length; i++)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if (edited.TryGetHeadRawVertexIndex(i) != plan.RenderToRaw[i])
                throw new InvalidDataException("重开的候选 DNA 改变了原始顶点编号。");
            if (plan.RenderToRaw[i] is { } id)
                raw[id] = neutral.Vertices[i].Position;
            else if (before.Vertices[i].Position != neutral.Vertices[i].Position)
                throw new InvalidDataException("重开的候选 DNA 改变了眼球、牙齿或其他非皮肤附件。");
        }

        var errors = plan.Targets.Select(Measure).ToArray();
        float pinMm = plan.Pins.Max(id => Vector3.Distance(plan.Raw[id], raw[id])) * 1000;
        bool passing = pinMm < .2f && plan.ManualPins.All(id => Vector3.Distance(plan.Raw[id], raw[id]) < .00002f);
        if (passing && plan.AutomaticNose)
        {
            passing = pinMm < .02f && PreservesPosedTriangles(before, neutral, plan.Skin, token, checkArea: true);
        }
        else if (passing && plan.AutomaticEyes is { } eyes)
        {
            var eyeErrors = eyes.Select(path =>
                new FaceContourCurveError(path.Name, path.Vertices.Length, EyeError(path.Before, path.Target),
                    EyeError(path.Vertices.Select(id => Project(raw[id], plan.Projection)).ToArray(), path.Target))).ToArray();
            errors = eyes.Zip(eyeErrors).Where(pair => pair.First.IsUpper != plan.LowerEyelids).Select(pair => pair.Second).ToArray();
            passing = pinMm < .02f && (plan.LowerEyelids ? eyeErrors : errors).All(error => error.AfterPixels < error.BeforePixels + .10f) &&
                errors.Sum(error => error.AfterPixels * error.AfterPixels) < errors.Sum(error => error.BeforePixels * error.BeforePixels) * .975f * .975f &&
                PreservesEyes(before, neutral, plan, token);
        }
        else if (passing && plan.AutomaticWitness is { } absolute)
        {
            var all = absolute.Select(Measure).ToArray();
            passing = all.All(error => error.AfterPixels <= error.BeforePixels + 1) &&
                all.Sum(After) < all.Sum(Before) && errors.Sum(After) < errors.Sum(Before) * .98f * .98f;
        }
        else if (passing)
            passing = errors.All(row => row.AfterPixels < row.BeforePixels * .9f);

        FaceContourCurveError Measure(CurvePath target)
        {
            var desired = target.Pixels.Zip(target.Deltas).Select(pair => pair.First + pair.Second);
            return new FaceContourCurveError(target.Curve.Name, target.Vertices.Length, Rms(target.Deltas.Select(delta => delta.Length())),
                Rms(target.Vertices.Select(id => Project(raw[id], plan.Projection)).Zip(desired).Select(pair => Vector2.Distance(pair.First, pair.Second))));
        }
        static float After(FaceContourCurveError error) => error.AfterPixels * error.AfterPixels * error.Vertices;
        static float Before(FaceContourCurveError error) => error.BeforePixels * error.BeforePixels * error.Vertices;
        if (passing && whole is not null)
        {
            float[] newCollars = MeasureCollars(edited, whole, token);
            passing = newCollars[0] <= WholeCharacter.SeamToleranceMm &&
                newCollars.Zip(oldCollars).All(pair => MathF.Abs(pair.First - pair.Second) < .001f);
        }
        for (int i = 0; passing && i < CheckExpressions.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (scene, gap) = EvaluateExpression(edited, whole, CheckExpressions[i], token);
            passing = SameRig(oldExpressions[i].Face.FaceRig, scene.FaceRig) &&
                PreservesPosedTriangles(oldExpressions[i].Face, scene, plan.Skin, token,
                    checkArea: plan.AutomaticEyes is not null || plan.AutomaticNose) &&
                MathF.Abs(gap - oldExpressions[i].Gap) < .001f &&
                (plan.AutomaticEyes is null || PreservesEyes(oldExpressions[i].Face, scene, plan, token));
        }
        return (passing, errors, pinMm);
    }

    private static (Scene Face, float Gap) EvaluateExpression(DnaDocument head, WholeCharacter? whole, FitCheckPose expression,
        CancellationToken token)
    {
        var pose = new FusionPreviewPose(expression, 22);
        var controls = pose.Controls(head);
        if (whole is null)
            return (head.EvaluateWardrobe(controls, null, token), 0);
        var (face, body) = head.EvaluateCharacterWardrobe(whole.Body, controls, pose.Body, null, token);
        return (face, WholeCharacter.SeamGapMm(body, face, token));
    }

    private static float[] MeasureCollars(DnaDocument head, WholeCharacter whole, CancellationToken token) =>
        Enumerable.Range(0, 8).Select(lod =>
        {
            int bodyLod = lod / 2;
            var face = head.EvaluatePreviewLod(head.NeutralControls(), lod, token);
            var body = whole.Body.EvaluatePreviewLod(whole.Body.NeutralControls(), bodyLod, token);
            return WholeCharacter.SeamGapMm(body, face, token, bodyLod, lod);
        }).ToArray();

    private static bool PreservesPosedTriangles(Scene before, Scene after, MeshPart skin, CancellationToken token, bool checkArea = false)
    {
        for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i += 3)
        {
            if ((i & 1023) == 0)
                token.ThrowIfCancellationRequested();
            uint a = before.Indices[i], b = before.Indices[i + 1], c = before.Indices[i + 2];
            Vector3 normal = TriangleNormal(before), changed = TriangleNormal(after);
            float area = normal.LengthSquared();
            if (area > 1e-19f && (!(Vector3.Dot(normal, changed) > 0) ||
                checkArea && !(changed.LengthSquared() >= area * .15f * .15f && changed.LengthSquared() <= area * 16)))
                return false;

            Vector3 TriangleNormal(Scene scene) => Vector3.Cross(scene.Vertices[b].Position - scene.Vertices[a].Position,
                scene.Vertices[c].Position - scene.Vertices[a].Position);
        }
        return true;
    }

    private static bool SameRig(SceneRigPose? before, SceneRigPose? after) => before is not null && after is not null &&
        before.Lod == after.Lod && before.HasBlendShapes == after.HasBlendShapes && before.Positions.SequenceEqual(after.Positions) &&
        before.Joints.Length == after.Joints.Length && before.Joints.Zip(after.Joints).All(pair => pair.First.Name == pair.Second.Name &&
            pair.First.Parent == pair.Second.Parent && pair.First.LodMask == pair.Second.LodMask &&
            pair.First.NeutralWorld.SequenceEqual(pair.Second.NeutralWorld));

    private static float[] Arc(Vector2[] pixels, float sourceLength)
    {
        var arc = new float[pixels.Length];
        for (int i = 1; i < arc.Length; i++)
            arc[i] = arc[i - 1] + Vector2.Distance(pixels[i - 1], pixels[i]);
        if (!(arc[^1] >= 1))
            throw new InvalidDataException("投影曲线长度不足。");
        float ratio = sourceLength / arc[^1];
        for (int i = 1; i < arc.Length - 1; i++)
            arc[i] *= ratio;
        arc[^1] = sourceLength;
        return arc;
    }

    private static float Rms(IEnumerable<float> samples) => MathF.Sqrt(samples.Average(value => value * value));
    private static (int, int) Edge(int a, int b) => (Math.Min(a, b), Math.Max(a, b));
    private static bool IsInnerLip(string name) => name.Contains("_inner_", StringComparison.Ordinal);
    private static string Opposite(string name) => name[..^1] + (name[^1] == 'r' ? 'l' : 'r');
    private static float EndpointError(ContourDraft.Curve curve, Vector2 first, Vector2 last) =>
        Vector2.Distance(first, curve.Source(0)) + Vector2.Distance(last, curve.Source(curve.Length));

    private static Vector2 Project(Vector3 point, Matrix4x4 projection)
    {
        var clip = Vector4.Transform(new Vector4(point, 1), projection);
        if (!(clip.W > 0))
            return new(float.NaN);
        return new((clip.X / clip.W + 1) * FaceTrackingFrame.Edge / 2, (1 - clip.Y / clip.W) * FaceTrackingFrame.Edge / 2);
    }

    private static Vector3 UnprojectOffset(Vector3 point, Vector2 offset, Matrix4x4 projection, Matrix4x4 inverse)
    {
        var clip = Vector4.Transform(new Vector4(point, 1), projection);
        var moved = Vector4.Transform(new Vector4(clip.X / clip.W + 2 * offset.X / FaceTrackingFrame.Edge,
            clip.Y / clip.W - 2 * offset.Y / FaceTrackingFrame.Edge, clip.Z / clip.W, 1), inverse);
        return new Vector3(moved.X, moved.Y, moved.Z) / moved.W;
    }

    private sealed class ProgressRange(IProgress<ImportProgress> parent) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => parent.Report(new(8 + value.Percent * 74 / 100, value.Stage));
    }
}
