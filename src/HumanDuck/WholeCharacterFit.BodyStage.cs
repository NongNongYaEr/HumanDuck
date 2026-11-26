using System.Numerics;

namespace HumanDuck;

internal readonly record struct BodyStageResult(WholeCharacter Character, float FloorDeltaMm);

internal static partial class WholeCharacterFit
{
    internal static BodyStageResult RunBodyStage(DnaDocument lockedHead, WholeCharacter current, string bodyTemplate,
        bool reset, Func<string> createScratch, CancellationToken token, IProgress<ImportProgress> progress,
        string? headFitSource = null)
    {
        token.ThrowIfCancellationRequested();
        if (current.Review is not { } review)
            throw new InvalidDataException("需要已保存的整身、头身分件或仅身体 GLB 来源。");
        var split = review.Reference.Split;
        var bodyOnly = review.Reference.BodyOnly;
        if (split is not null && bodyOnly is not null || (split is null) != (review.BodySourceFile is null))
            throw new InvalidDataException("人物记录中的源 GLB 与导入方式不匹配。");
        string[] inputs = review.BodySourceFile is { } rawBody ?
            [bodyTemplate, lockedHead.Source, current.Body.Source, review.SourceFile, rawBody] :
            [bodyTemplate, lockedHead.Source, current.Body.Source, review.SourceFile];
        if (headFitSource is not null)
            inputs = [.. inputs, headFitSource];
        var ownedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WholeCharacter? best = null;
        try
        {
            progress.Report(new(3, "保留当前头部和原始来源"));
            var firstPart = split?.Head ?? bodyOnly?.Source;
            string firstSource = CopySource(review.SourceFile, firstPart);
            string? secondSource = split is null ? null : CopySource(review.BodySourceFile!, split.Body);
            Scene? fullSource = null;
            if (firstPart is null)
            {
                if (headFitSource is not null && !FitProject.HashFile(firstSource, token)
                    .Equals(FitProject.HashFile(headFitSource, token), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("原始整身 GLB 与人物中的头部拟合来源不匹配。");
                fullSource = GlbReader.Read(firstSource, token, Stage(5, 14));
                ValidateWholeSource(fullSource, review, token);
            }
            using var donor = DnaDocument.OpenBody(bodyTemplate);
            var head = lockedHead.EvaluateWardrobe(lockedHead.NeutralControls(), null, token);
            var donorBody = donor.Evaluate(donor.NeutralControls());
            Vector3 headCenter = WholeCharacter.HeadCollar(head, token).Center;
            Vector3 donorCenter = CollarCenter(donorBody);
            var reference = Measure(donorBody, donorCenter);
            BodyFrame target;
            if (reset)
                target = reference.Translate(headCenter - donorCenter);
            else if (fullSource is not null)
                target = BodyProfile.Measure(fullSource, token).Translate(review.Reference.Offset);
            else
            {
                var source = GlbReader.Read(secondSource ?? firstSource, token, Stage(5, 14));
                Vector3 sourceCenter = CollarCenter(source);
                var offset = headCenter - sourceCenter;
                if (!(offset.LengthSquared() <= BodyOnlyMaximumSourceOffset * BodyOnlyMaximumSourceOffset))
                    throw new InvalidDataException("身体源 GLB 距离当前头部过远。");
                target = Measure(source, sourceCenter).Translate(offset);
            }
            float bestError = float.PositiveInfinity;
            var request = target;
            BodyDimensions fitted = default;
            for (int pass = 0; pass < (reset ? 1 : 3); pass++)
            {
                token.ThrowIfCancellationRequested();
                int from = 16 + pass * 25;
                string shapedPath = Scratch(), resultPath = Scratch();
                WholeCharacter? candidate = null;
                DnaDocument? body = null;
                try
                {
                    donor.FitBodyProportions(shapedPath, reference, request, token, Stage(from, from + 10));
                    using var shaped = DnaDocument.OpenBody(shapedPath);
                    float before = lockedHead.FitBodyToLockedFace(shaped, resultPath, token, Stage(from + 10, from + 23));
                    string[] documentInputs = secondSource is null ? [.. inputs, firstSource] : [.. inputs, firstSource, secondSource];
                    body = current.Body.OpenBodyStageResult(resultPath, documentInputs);
                    var neutral = body.Evaluate(body.NeutralControls());
                    float after = ValidateBodyOnlyDnaPair(lockedHead, body, head, neutral, token);
                    candidate = new(body, neutral, Path.GetFullPath(bodyTemplate), before, after);
                    body = null;
                    var measured = BodyProfile.Measure(WholeCharacter.Assemble(head, neutral), token);
                    float error = Error(target.Dimensions, measured.Dimensions);
                    if (error < bestError)
                    {
                        best?.Dispose();
                        (best, bestError, fitted) = (candidate, error, measured.Dimensions);
                        candidate = null;
                    }
                    if (bestError < 6)
                        break;
                    request = Refine(request, target, measured);
                }
                catch (InvalidDataException) when (best is not null)
                {
                    // A later sizing pass can exceed the locked collar range. Keep the best validated result.
                    break;
                }
                finally
                {
                    body?.Dispose();
                    candidate?.Dispose();
                    DnaDocument.DeleteScratch(shapedPath);
                    if (best?.Body.Source != resultPath)
                        DnaDocument.DeleteScratch(resultPath);
                }
            }
            if (best is null)
                throw new InvalidDataException("未生成可用的身体求解结果。");
            progress.Report(new(94, "核对身体、领口和原始来源"));
            token.ThrowIfCancellationRequested();
            best.Review = new(review.Original, firstSource, review.Reference with { Fitted = fitted }, secondSource);
            best.Fusion = current.Fusion;
            best.FusionBase = current.FusionBase;
            var result = new BodyStageResult(best, (best.NeutralBody.Minimum.Y - current.NeutralBody.Minimum.Y) * 1000);
            ownedFiles.Remove(firstSource);
            if (secondSource is not null)
                ownedFiles.Remove(secondSource);
            ownedFiles.Remove(best.Body.Source);
            best = null;
            return result;

            Vector3 CollarCenter(Scene body)
            {
                var ring = SplitSourceCollar.ReadBodySourceCollar(body, token);
                return ring.Aggregate(Vector3.Zero, (sum, point) => sum + point) / ring.Length;
            }

            BodyFrame Measure(Scene body, Vector3 collar) => BodyProfile.Measure(
                WholeCharacter.Assemble(Translate(head, collar - headCenter, token), body), token);
        }
        finally
        {
            best?.Dispose();
            foreach (string file in ownedFiles)
                DnaDocument.DeleteScratch(file);
        }

        string Scratch()
        {
            string path = Path.GetFullPath(createScratch());
            if (lockedHead.IsInputPath(path) || current.Body.IsInputPath(path) || inputs.Any(input =>
                Path.GetFullPath(input).Equals(path, StringComparison.OrdinalIgnoreCase)) || ownedFiles.Contains(path))
                throw new IOException("身体求解的临时文件必须与源 GLB、模板和当前 DNA 独立。");
            using (var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                if (file.Length != 0)
                    throw new IOException("身体求解需要空的私有临时文件。");
            ownedFiles.Add(path);
            return path;
        }

        string CopySource(string original, WholeFitSourcePart? expected)
        {
            string copy = Scratch();
            FitProject.SnapshotSource(original, copy, token);
            if (expected is not null && (new FileInfo(copy).Length != expected.Length ||
                !FitProject.HashFile(copy, token).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("原始 GLB 与人物记录的来源校验值不匹配。");
            return copy;
        }

        IProgress<ImportProgress> Stage(int from, int to) => new Step(value =>
            progress.Report(new(from + value.Percent * (to - from) / 100, value.Stage)));

    }

    private static void ValidateWholeSource(Scene source, WholeFitReview review, CancellationToken token)
    {
        var original = review.Original;
        var offset = review.Reference.Offset;
        const string mismatch = "原始整身 GLB 与保留的对照网格不匹配。";
        if (source.Minimum + offset != original.Minimum || source.Maximum + offset != original.Maximum ||
            source.Vertices.Length != original.Vertices.Length || !source.Parts.SequenceEqual(original.Parts) ||
            !source.Indices.AsSpan().SequenceEqual(original.Indices))
            throw new InvalidDataException(mismatch);
        for (int i = 0; i < source.Vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var vertex = source.Vertices[i];
            if ((vertex with { Position = vertex.Position + offset }) != original.Vertices[i])
                throw new InvalidDataException(mismatch);
        }
    }
}
