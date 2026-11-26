using System.Numerics;

namespace HumanDuck;

internal static partial class WholeCharacterFit
{
    internal const float BodyOnlyMaximumSourceOffset = 100;

    internal static string? LocalBodyBlendMask()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorBodyBlend", "masks_face.json");
        return File.Exists(path) ? path : null;
    }

    internal static (DnaDocument Head, Scene Neutral, WholeCharacter Character) RunBodyOnly(
        string bodyGlb, DnaDocument headSource, string bodyTemplate, Func<string> createScratch, CancellationToken token,
        IProgress<ImportProgress> progress, string? bodyBlendMask = null)
    {
        token.ThrowIfCancellationRequested();
        if (headSource.GlobalFitResidual is not null || headSource.IdentitySculptBaseline is not null)
            throw new InvalidDataException("请先另存并重开已定稿的头部 DNA，再拟合身体，以保留现有头部拟合工程。");
        string[] protectedInputs = bodyBlendMask is null ? [bodyGlb, headSource.Source, bodyTemplate] :
            [bodyGlb, headSource.Source, bodyTemplate, bodyBlendMask];
        var files = new List<string>();
        DnaDocument? head = null, body = null;
        WholeCharacter? character = null;
        try
        {
            progress.Report(new(3, "保存并识别原始身体 GLB"));
            string sourcePath = Scratch();
            FitProject.SnapshotSource(bodyGlb, sourcePath, token);
            var raw = GlbReader.Read(sourcePath, token, Stage(3, 13));
            var ring = SplitSourceCollar.ReadBodySourceCollar(raw, token);
            using var bodyDonor = DnaDocument.OpenBody(bodyTemplate);
            var neutralHead = headSource.Evaluate(headSource.NeutralControls());
            var neutralBody = bodyDonor.Evaluate(bodyDonor.NeutralControls());
            Vector3 headCenter = WholeCharacter.HeadCollar(neutralHead, token).Center;
            var reference = Measure(neutralBody, SplitSourceCollar.ReadBodySourceCollar(neutralBody, token));
            var offset = FloorCenter(neutralBody) - FloorCenter(raw);
            if (!(offset.LengthSquared() <= BodyOnlyMaximumSourceOffset * BodyOnlyMaximumSourceOffset))
                throw new InvalidDataException("身体源 GLB 距离角色原点过远，请将其移动到原点附近。");
            var target = Measure(raw, ring).Translate(offset);
            var targetRing = ring.Select(point => point + offset).ToArray();

            string? bestBody = null;
            float bestError = float.PositiveInfinity;
            var request = target;
            for (int pass = 0; pass < 3; pass++)
            {
                token.ThrowIfCancellationRequested();
                string candidatePath = Scratch();
                try
                {
                    bodyDonor.FitBodyProportions(candidatePath, reference, request, token, Stage(16 + 13 * pass, 29 + 13 * pass));
                    using var candidate = DnaDocument.OpenBody(candidatePath);
                    var scene = candidate.Evaluate(candidate.NeutralControls());
                    var measured = Measure(scene, SplitSourceCollar.ReadBodySourceCollar(scene, token));
                    float error = Error(target.Dimensions, measured.Dimensions);
                    if (error < bestError)
                        (bestBody, bestError) = (candidatePath, error);
                    if (bestError < 6)
                        break;
                    request = Refine(request, target, measured);
                }
                catch (InvalidDataException) when (bestBody is not null)
                {
                    break;
                }
            }
            if (bestBody is null)
                throw new InvalidDataException("没有可用的身体比例拟合结果。");

            string placedHead = Scratch(), placedBody = Scratch();
            using (var shaped = DnaDocument.OpenBody(bestBody))
            {
                var neck = headSource.ConformBodyOnlyNeck(shaped, targetRing, bodyBlendMask,
                    placedHead, placedBody, token, Stage(55, 92));
                string[] documentInputs = [.. protectedInputs, sourcePath];
                head = headSource.OpenEditedHead(placedHead, documentInputs);
                body = DnaDocument.OpenBody(placedBody, ownsSource: true, protectedInputs: documentInputs);
                var face = head.Evaluate(head.NeutralControls());
                var skin = body.Evaluate(body.NeutralControls());
                float gap = ValidateBodyOnlyDnaPair(head, body, face, skin, token);
                var measured = BodyProfile.Measure(WholeCharacter.Assemble(face, skin), token);
                var sourcePart = new WholeFitSourcePart(Path.GetFileName(bodyGlb), new FileInfo(sourcePath).Length,
                    FitProject.HashFile(sourcePath, token));
                var referenceData = new WholeFitReference(sourcePart.Name, offset, "保留现有头部并适配身体领口",
                    target.Dimensions, reference.Dimensions, measured.Dimensions, BodyOnly: new(sourcePart,
                        neck.HeadPlacement, neck.SourceGapMm, bodyBlendMask is not null));
                character = new(body, skin, Path.GetFullPath(bodyTemplate), neck.BeforeMm, gap)
                {
                    Review = new(Translate(raw, offset, token), sourcePath, referenceData)
                };
                body = null;
                token.ThrowIfCancellationRequested();
                var result = (head, face, character);
                files.Remove(placedHead);
                files.Remove(placedBody);
                files.Remove(sourcePath);
                head = null;
                character = null;
                return result;
            }

            BodyFrame Measure(Scene scene, Vector3[] boundary)
            {
                var center = boundary.Aggregate(Vector3.Zero, (sum, point) => sum + point) / boundary.Length;
                return BodyProfile.Measure(WholeCharacter.Assemble(Translate(neutralHead, center - headCenter, token), scene), token);
            }
        }
        finally
        {
            character?.Dispose();
            body?.Dispose();
            head?.Dispose();
            foreach (string file in files)
                DnaDocument.DeleteScratch(file);
        }

        string Scratch()
        {
            string path = Path.GetFullPath(createScratch());
            if (headSource.IsInputPath(path) || protectedInputs.Any(input =>
                Path.GetFullPath(input).Equals(path, StringComparison.OrdinalIgnoreCase)) ||
                files.Contains(path, StringComparer.OrdinalIgnoreCase))
                throw new IOException("仅身体拟合的临时文件必须与源 GLB、模板和遮罩独立。");
            using (var scratch = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                if (scratch.Length != 0)
                    throw new IOException("仅身体拟合需要空的私有临时文件。");
            files.Add(path);
            return path;
        }

        IProgress<ImportProgress> Stage(int from, int to) => new Step(value =>
            progress.Report(new(from + value.Percent * (to - from) / 100, value.Stage)));
    }

    internal static float ValidateBodyOnlyDnaPair(DnaDocument head, DnaDocument body, Scene neutralHead, Scene neutralBody,
        CancellationToken token)
    {
        if (head.Metadata.LodCount != 8 || body.Metadata.LodCount != 4)
            throw new InvalidDataException("仅身体拟合需要完整的八级头部和四级身体 DNA。");
        float peak = 0;
        var headControls = head.NeutralControls();
        var bodyControls = body.NeutralControls();
        for (int lod = 0; lod < head.Metadata.LodCount; lod++)
        {
            int bodyLod = lod / 2;
            var face = lod == 0 ? neutralHead : head.EvaluatePreviewLod(headControls, lod, token);
            if (lod != 0 && lod % 2 == 0)
                neutralBody = body.EvaluatePreviewLod(bodyControls, bodyLod, token);
            float gap = WholeCharacter.SeamGapMm(neutralBody, face, token, bodyLod, lod);
            if (!(gap <= WholeCharacter.SeamToleranceMm))
                throw new InvalidDataException($"头部 LOD {lod} 与身体 LOD {bodyLod} 未通过领口检查。");
            peak = Math.Max(peak, gap);
        }
        return peak;
    }

    private static Vector3 FloorCenter(Scene scene) => new((scene.Minimum.X + scene.Maximum.X) * .5f, scene.Minimum.Y,
        (scene.Minimum.Z + scene.Maximum.Z) * .5f);
}
