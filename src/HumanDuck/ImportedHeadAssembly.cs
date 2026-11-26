using System.Numerics;

namespace HumanDuck;

internal static class ImportedHeadAssembly
{
    internal sealed record Result(DnaDocument Head, DnaDocument? Initial, Scene Face, FitComparison? Fit, WholeCharacter Character);

    internal static Result Match(DnaDocument head, DnaDocument? initial, FitComparison? fit, string templates,
        Func<string> scratch, CancellationToken token, IProgress<ImportProgress> progress, bool preserveHeadSize = false)
    {
        string template = Path.Combine(templates, "整身-身体.dna");
        using var donor = DnaDocument.OpenBody(template);
        var skin = donor.Evaluate(donor.NeutralControls());
        var face = head.EvaluateNeutralWithoutWardrobe();
        if (head.Metadata.LodCount != 8 || face.FaceRig is not { } rig ||
            !new[] { "head", "neck_01", "neck_02" }.All(name => rig.Joints.Any(joint => joint.Name == name)))
            throw new InvalidDataException("自动配身需要含 head、neck_01、neck_02 骨骼的八级 MetaHuman 头部 DNA。其他绑定可先导出中性静态 GLB，再用「从头模自动还原」。");
        float before = WholeCharacter.SeamGapMm(skin, face, token);
        DnaDocument? placedHead = null, placedInitial = null, body = null;
        string? bodyPath = null;
        try
        {
            // A scan may arrive in arbitrary units. Preserve an authored sculpt's replay coordinate system.
            if (before > WholeCharacter.SeamToleranceMm && head.GlobalFitSculptRecipe is null &&
                initial?.GlobalFitSculptRecipe is null && head.GlobalFitResidual is not { IsGlb: false } &&
                initial?.GlobalFitResidual is not { IsGlb: false })
            {
                var placement = Placement.For(face, skin, templates, before, preserveHeadSize, token);
                if (placement is { } transform)
                {
                    placedHead = transform.Apply(head, scratch, token);
                    if (initial is not null)
                        placedInitial = transform.Apply(initial, scratch, token);

                    if ((initial ?? head).GlobalFitResidual is { IsGlb: true } original)
                    {
                        string residualPath = scratch();
                        try
                        {
                            var residual = DnaDocument.PlaceGlbResidual(original, residualPath, transform.Scale, transform.Offset, token);
                            (placedInitial ?? placedHead).GlobalFitResidual = residual;
                            if (head.GlobalFitResidual is { } active)
                                placedHead.GlobalFitResidual = residual with { Value = active.Value };
                        }
                        finally { DnaDocument.DeleteScratch(residualPath); }
                    }
                    head = placedHead;
                    initial = placedInitial;
                    face = head.EvaluateNeutralWithoutWardrobe();
                    if (fit is not null)
                        fit = transform.Apply(fit, initial?.EvaluateNeutralWithoutWardrobe() ?? face, token);
                }
            }
            bodyPath = scratch();
            head.FitBodyToLockedFace(donor, bodyPath, token, progress);
            body = donor.OpenBodyStageResult(bodyPath, [head.Source]);
            var preview = head.Evaluate(head.NeutralControls());
            var character = WholeCharacter.FromMatchedBody(head, body, face, token, template, before);
            placedHead = placedInitial = body = null;
            bodyPath = null;
            return new(head, initial, preview, fit, character);
        }
        finally
        {
            placedHead?.Dispose();
            placedInitial?.Dispose();
            body?.Dispose();
            if (bodyPath is not null) DnaDocument.DeleteScratch(bodyPath);
        }
    }

    private readonly record struct Placement(float Scale, Vector3 Offset)
    {
        internal static Placement? For(Scene face, Scene body, string templates, float gapMm, bool preserveHeadSize, CancellationToken token)
        {
            var sourceCollar = WholeCharacter.ImportCollar(face, false, token);
            var targetCollar = WholeCharacter.ImportCollar(body, true, token);
            float collarRatio = targetCollar.Width / sourceCollar.Width;
            float scale = 1;
            if (!preserveHeadSize && (collarRatio is < .92f or > 1.08f))
            {
                using var reference = DnaDocument.Open(Path.Combine(templates, "整身-头部.dna"));
                float heightRatio = HeadHeight(reference.EvaluateNeutralWithoutWardrobe()) / HeadHeight(face);
                // Skull and neckline must independently indicate the same direction of scale error.
                if (((heightRatio < .92f && collarRatio < .92f) || (heightRatio > 1.08f && collarRatio > 1.08f)) &&
                    heightRatio / collarRatio is > .82f and < 1.22f)
                    scale = heightRatio;
            }
            if (scale == 1 && gapMm <= 30)
                return null;
            return new(scale, targetCollar.Center - sourceCollar.Center * scale);
        }

        private static float HeadHeight(Scene face)
        {
            var rig = face.FaceRig ?? throw new InvalidDataException("头部缺少绑定骨架。");
            int chin = Array.FindIndex(rig.Joints, joint => joint.Name == "FACIAL_C_Chin3");
            var skin = face.Parts.Single(p => p.Node == "head_lod0_mesh");
            float crown = float.NegativeInfinity;
            foreach (uint vertex in face.Indices.AsSpan(skin.FirstIndex, skin.IndexCount))
                crown = Math.Max(crown, face.Vertices[vertex].Position.Y);
            if (chin < 0 || !(crown - rig.Positions[chin].Y > 0))
                throw new InvalidDataException("无法根据颅顶和下巴校准头身比例。");
            return crown - rig.Positions[chin].Y;
        }

        internal DnaDocument Apply(DnaDocument document, Func<string> scratch, CancellationToken token)
        {
            string path = scratch();
            try
            {
                document.PlaceHead(path, Scale, Offset, token, null);
                return document.OpenEditedHead(path);
            }
            catch
            {
                DnaDocument.DeleteScratch(path);
                throw;
            }
        }

        internal FitComparison Apply(FitComparison fit, Scene neutral, CancellationToken token)
        {
            float scale = Scale;
            FitRegion Resize(FitRegion region) => region with { RmsMm = region.RmsMm * scale };
            var r = fit.Regions;
            var regions = r with
            {
                InputToCm = r.InputToCm * scale, AlignedCenter = r.AlignedCenter * scale + Offset * 100,
                Eyelids = Resize(r.Eyelids), Nose = Resize(r.Nose), Lips = Resize(r.Lips)
            };
            var source = fit.Source;
            var vertices = new Vertex[source.Vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var vertex = source.Vertices[i];
                vertices[i] = vertex with { Position = vertex.Position * scale + Offset };
            }
            var tracking = fit.FaceTracking;
            if (tracking is { Frame: var frame })
                tracking = tracking with { Frame = frame with { Target = frame.Target * scale + Offset,
                    Radius = frame.Radius * scale, Distance = frame.Distance * scale } };
            return fit with
            {
                Source = source with { Vertices = vertices, Minimum = source.Minimum * scale + Offset, Maximum = source.Maximum * scale + Offset },
                Neutral = neutral, Regions = regions, FaceTracking = tracking,
                Stats = fit.Stats with { BeforeRmsMm = fit.Stats.BeforeRmsMm * scale, AfterRmsMm = fit.Stats.AfterRmsMm * scale }
            };
        }
    }
}
