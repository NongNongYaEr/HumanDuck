using System.Numerics;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record WholeFitReference(string SourceName, Vector3 Offset, string HeadRecognition,
    BodyDimensions Source, BodyDimensions Template, BodyDimensions Fitted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WholeFitSplitSource? Split = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WholeFitBodySource? BodyOnly = null);

internal sealed record WholeFitSourcePart(string Name, long Length, string Sha256);
internal sealed record WholeFitSplitSource(WholeFitSourcePart Head, WholeFitSourcePart Body);
internal sealed record WholeFitBodySource(WholeFitSourcePart Source, Vector3 HeadPlacement,
    float SourceCollarGapMm, bool StockBlendMask);

internal sealed record WholeFitReview(Scene Original, string SourceFile, WholeFitReference Reference, string? BodySourceFile = null)
{
    internal void DeleteSources()
    {
        DnaDocument.DeleteScratch(SourceFile);
        if (BodySourceFile is { } body)
            DnaDocument.DeleteScratch(body);
    }
}

internal static partial class WholeCharacterFit
{
    internal static (DnaDocument Head, Scene Neutral, WholeCharacter Character, FitComparison HeadReview) Run(string glb, string faceTemplate,
        string bodyTemplate, Func<string> createScratch, CancellationToken token, IProgress<ImportProgress> progress) =>
        RunCore(glb, null, faceTemplate, bodyTemplate, createScratch, token, progress);

    internal static (DnaDocument Head, Scene Neutral, WholeCharacter Character, FitComparison HeadReview) RunSplit(
        string headGlb, string bodyGlb, string faceTemplate, string bodyTemplate, Func<string> createScratch,
        CancellationToken token, IProgress<ImportProgress> progress) =>
        RunCore(headGlb, bodyGlb, faceTemplate, bodyTemplate, createScratch, token, progress);

    private static (DnaDocument Head, Scene Neutral, WholeCharacter Character, FitComparison HeadReview) RunCore(
        string glb, string? bodyGlb, string faceTemplate, string bodyTemplate, Func<string> createScratch,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        var files = new List<string>();
        DnaDocument? head = null;
        WholeCharacter? character = null;
        try
        {
            if (bodyGlb is not null && string.Equals(Path.GetFullPath(glb), Path.GetFullPath(bodyGlb), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("头部和身体需要选择各自独立的 GLB 文件。");
            string sourceName = Path.GetFileName(glb);
            string sourceLabel = bodyGlb is null ? "读取整身静态 GLB" : "读取头部静态 GLB";
            progress.Report(new(3, sourceLabel));
            string sourceFile = Scratch();
            FitProject.SnapshotSource(glb, sourceFile, token);
            var original = GlbReader.Read(sourceFile, token, Stage(3, bodyGlb is null ? 12 : 7, sourceLabel));
            Scene? explicitHead = null;
            string? bodySourceFile = null;
            WholeFitSplitSource? split = null;
            if (bodyGlb is not null)
            {
                bodySourceFile = Scratch();
                FitProject.SnapshotSource(bodyGlb, bodySourceFile, token);
                var explicitBody = GlbReader.Read(bodySourceFile, token, Stage(7, 12, "读取身体静态 GLB"));
                progress.Report(new(13, "校验头身源 GLB 的共同领口"));
                SplitSourceCollar.Validate(original, explicitBody, token);
                explicitHead = original;
                original = WholeCharacter.Assemble(explicitHead, explicitBody);
                split = new(Describe(glb, sourceFile), Describe(bodyGlb, bodySourceFile));
            }
            progress.Report(new(14, "识别头部和身体比例"));
            var source = BodyProfile.Measure(original, token);
            using var faceDonor = DnaDocument.Open(faceTemplate);
            using var bodyDonor = DnaDocument.OpenBody(bodyTemplate);
            var referenceHead = faceDonor.Evaluate(faceDonor.NeutralControls());
            var reference = BodyProfile.Measure(WholeCharacter.Assemble(referenceHead,
                bodyDonor.Evaluate(bodyDonor.NeutralControls())), token);
            string recognition = "头身分件 GLB";
            var isolated = explicitHead ?? BodyProfile.Head(original, source, referenceHead, reference, token, out recognition);
            var offset = new Vector3(reference.CenterX - source.CenterX, reference.Floor - source.Floor,
                reference.CenterZ - source.CenterZ);
            var aligned = Translate(original, offset, token);
            source = source.Translate(offset);

            progress.Report(new(23, $"{recognition} · 拟合头部 DNA"));
            var fit = HeadSurfaceFit.Run(faceDonor, isolated, Scratch, token, Stage(23, 54, "拟合头部 DNA"), bodyDonor);
            var stats = fit.Stats;
            var placement = fit.Review;
            if (stats.YawDegrees != 0)
                throw new InvalidDataException("整身拟合需要面向 +Z 的中性 A 姿势，请旋转原始 GLB 后重试。");
            if (!float.IsFinite(placement.InputToCm) || placement.InputToCm <= 0)
                throw new InvalidDataException("头部比例和位置无法还原到整身坐标。");
            string positioned = Scratch();
            string[] protectedInputs = bodyGlb is null ? [glb, faceTemplate, bodyTemplate] : [glb, bodyGlb, faceTemplate, bodyTemplate];
            float fitScale = 100 / placement.InputToCm;
            var placementOffset = placement.InputCenter - placement.AlignedCenter / placement.InputToCm + offset;
            using (var face = DnaDocument.Open(fit.DnaPath))
                face.PlaceHead(positioned, fitScale, placementOffset, token, Stage(54, 62, "还原头部比例和位置"));
            head = DnaDocument.Open(positioned, ownsSource: true, protectedInputs: protectedInputs);
            if (HeadFitResidual.ReadGlb(fit.ResidualPath) is { } residual)
                head.GlobalFitResidual = DnaDocument.PlaceGlbResidual(residual, Scratch(), fitScale, placementOffset, token);

            var neutral = head.Evaluate(head.NeutralControls());
            string? bestBody = null;
            WholeFitReference? bestReference = null;
            float bestError = float.PositiveInfinity;
            var request = source;
            for (int pass = 0; pass < 3; pass++)
            {
                token.ThrowIfCancellationRequested();
                int start = 62 + pass * 10;
                progress.Report(new(start, pass == 0 ? "匹配肩宽、躯干和四肢长度" : "校正尺寸实测偏差"));
                string scaled = Scratch(), matched = Scratch();
                WholeCharacter? candidate = null;
                try
                {
                    bodyDonor.FitBodyProportions(scaled, reference, request, token, Stage(start, start + 6, "拟合身体比例与绑定"));
                    using var shaped = DnaDocument.OpenBody(scaled);
                    candidate = WholeCharacter.FitSeam(head, shaped, bodyTemplate, matched, token,
                        Stage(start + 6, start + 10, "适配头颈接缝"), protectedInputs);
                    var output = BodyProfile.Measure(candidate.Assemble(neutral), token);
                    float error = Error(source.Dimensions, output.Dimensions);
                    if (error < bestError)
                    {
                        bestReference = new(sourceName, offset, recognition,
                            source.Dimensions, reference.Dimensions, output.Dimensions, split);
                        character?.Dispose();
                        character = candidate;
                        candidate = null;
                        (bestBody, bestError) = (matched, error);
                    }
                    if (bestError < 6)
                        break;
                    request = Refine(request, source, output);
                }
                catch (InvalidDataException) when (character is not null)
                {
                    // A later adjustment can exceed the mesh safeguards. Keep the best validated result.
                    break;
                }
                finally
                {
                    candidate?.Dispose();
                }
            }
            token.ThrowIfCancellationRequested();
            if (character is null)
                throw new InvalidDataException("没有可用的身体拟合结果。");
            progress.Report(new(94, "保存可重开的整身源与面部锚点对照"));
            string headSource = Scratch();
            FitProject.SnapshotSource(sourceFile, headSource, token);
            var headStats = stats with { BeforeRmsMm = stats.BeforeRmsMm * fitScale, AfterRmsMm = stats.AfterRmsMm * fitScale };
            var headRegions = new GlbFitReview(Vector3.Zero, offset * 100, 100,
                Scale(placement.Eyelids), Scale(placement.Nose), Scale(placement.Lips));
            var headReview = new FitComparison(explicitHead is null ? aligned : Translate(explicitHead, offset, token),
                neutral, headStats, headRegions, headSource, sourceName, NoseOcclusion: fit.Occlusion);
            var result = (head, neutral, character, headReview);
            character.Review = new(aligned, sourceFile, bestReference!, bodySourceFile);
            files.Remove(sourceFile);
            if (bodySourceFile is not null)
                files.Remove(bodySourceFile);
            files.Remove(headSource);
            files.Remove(positioned);
            files.Remove(bestBody!);
            head = null;
            character = null;
            return result;

            FitRegion Scale(FitRegion region) => region with { RmsMm = region.RmsMm * fitScale };
        }
        finally
        {
            character?.Dispose();
            head?.Dispose();
            foreach (var file in files)
                DnaDocument.DeleteScratch(file);
        }

        string Scratch()
        {
            var file = createScratch();
            files.Add(file);
            return file;
        }

        IProgress<ImportProgress> Stage(int from, int to, string label) => new Step(value =>
            progress.Report(new(from + value.Percent * (to - from) / 100, label)));

        WholeFitSourcePart Describe(string originalPath, string snapshot) =>
            new(Path.GetFileName(originalPath), new FileInfo(snapshot).Length, FitProject.HashFile(snapshot, token));
    }

    private static BodyFrame Refine(BodyFrame request, BodyFrame target, BodyFrame actual)
    {
        const float gain = .8f;
        return request with
        {
            Crotch = request.Crotch + (target.Crotch - actual.Crotch) * gain,
            Shoulder = request.Shoulder + (target.Shoulder - actual.Shoulder) * gain,
            ShoulderWidth = request.ShoulderWidth + (target.ShoulderWidth - actual.ShoulderWidth) * gain,
            LeftHand = request.LeftHand + (target.LeftHand - actual.LeftHand) * gain,
            RightHand = request.RightHand + (target.RightHand - actual.RightHand) * gain
        };
    }

    private static float Error(BodyDimensions target, BodyDimensions actual) =>
        MathF.Abs(target.ShoulderMm - actual.ShoulderMm) + MathF.Abs(target.TorsoMm - actual.TorsoMm) +
        MathF.Abs(target.LeftArmMm - actual.LeftArmMm) + MathF.Abs(target.RightArmMm - actual.RightArmMm) +
        MathF.Abs(target.LegMm - actual.LegMm);

    internal static Scene Translate(Scene scene, Vector3 offset, CancellationToken token)
    {
        var vertices = new Vertex[scene.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var vertex = scene.Vertices[i];
            vertices[i] = vertex with { Position = vertex.Position + offset };
        }
        return scene with { Vertices = vertices, Minimum = scene.Minimum + offset, Maximum = scene.Maximum + offset,
            FaceRig = ShiftRig(scene.FaceRig), BodyRig = ShiftRig(scene.BodyRig) };

        SceneRigPose? ShiftRig(SceneRigPose? rig) =>
            rig is null ? null : rig with { Positions = rig.Positions.Select(position => position + offset).ToArray() };
    }

    private sealed class Step(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }
}
