using System.Numerics;

namespace HumanDuck;

internal sealed record FusionSculptCorrection(LibraryCharacter Entry, bool Body, SculptTriangleIssue Issue, float FitMm);
internal sealed class FusionSculptException(LibraryCharacter entry, Exception inner)
    : IOException($"「{entry.Name}」的雕刻绑定未通过。请在自由雕刻中检查并生成绑定 DNA。{inner.Message}", inner)
{
    internal LibraryCharacter Entry { get; } = entry;
}

internal sealed partial class CharacterFusion
{
    internal FusionSculptCorrection[] SculptCorrections { get; private init; } = [];

    private static OpenedLibraryCharacter PrepareSculptDonor(OpenedLibraryCharacter donor, Func<string> scratch,
        List<FusionSculptCorrection> corrections, CancellationToken token, IProgress<ImportProgress> progress)
    {
        if (donor.SculptDraft is not { } draft)
            return donor;
        progress.Report(new(71, $"准备「{donor.Entry.Name}」的雕刻绑定"));
        DnaDocument? boundHead = null, boundBody = null;
        try
        {
            var originalBody = donor.Character.Body;
            var headBasis = donor.Head.ReadSculptBasis(token);
            var bodyBasis = originalBody.ReadSculptBasis(token);
            draft.Head.CheckBasis(headBasis);
            draft.Body.CheckBasis(bodyBasis);
            var seam = SculptSeamSegment.FromHead(headBasis, draft.Head.Offsets);
            if (seam.Length > 0 || bodyBasis.CollarVertices.Any(i => draft.Body.Offsets[i] != Vector3.Zero))
            {
                var matches = SculptSkinSurface.MatchSeam(headBasis, bodyBasis);
                if (matches is null || matches.Where((headIndex, i) =>
                    draft.Head.Offsets[headIndex] != draft.Body.Offsets[bodyBasis.CollarVertices[i]]).Any())
                    throw new InvalidDataException("雕刻稿的头身接缝位移不一致。");
            }
            bool needsHead = !draft.Dental.IsEmpty || !draft.Eyes.IsEmpty || draft.Head.Offsets.Any(v => v != Vector3.Zero);
            if (needsHead)
                boundHead = Bind(donor.Head, headBasis, draft.Head.Offsets, false);
            if (draft.Body.Offsets.Any(v => v != Vector3.Zero))
                boundBody = Bind(originalBody, bodyBasis, draft.Body.Offsets, true);
            if (boundHead is null && boundBody is null)
                return donor;
            var head = boundHead ?? donor.Head;
            var neutral = head.Evaluate(head.NeutralControls());
            var body = boundBody?.Evaluate(boundBody.NeutralControls()) ?? donor.Character.NeutralBody;
            var character = boundBody is null ? donor.Character :
                new WholeCharacter(boundBody, body, donor.Character.Template, donor.Character.BeforeMm, donor.Character.AfterMm);
            WholeCharacter.ValidateSculptSeam(donor.Head, originalBody, head, character, neutral, body, seam.Length > 0, token);
            character.InvalidateCollar();
            var (face, preview) = character.Evaluate(head, donor.FacePose, donor.BodyPose);
            var prepared = donor with { Head = head, Character = character, Face = face, Preview = preview,
                PackageSha256 = null, NeutralLumenPreview = null, SculptDraft = null };
            // The returned record owns the shared fit assets and the unchanged half of the character.
            if (boundHead is not null) donor.Head.Dispose();
            if (boundBody is not null) donor.Character.Dispose();
            boundHead = boundBody = null;
            return prepared;

            DnaDocument Bind(DnaDocument source, DnaSculptBasis basis, Vector3[] offsets, bool isBody)
            {
                var check = new SculptBindingCheck(.25f);
                var fitted = new Vector3[offsets.Length];
                string path = scratch();
                DnaDocument? candidate = null;
                try
                {
                    candidate = source.ApplySculptOffsets(path, basis, offsets, token, null, seam,
                        isBody ? default : draft.Dental, fitted, check, isBody ? default : draft.Eyes);
                    float fitMm = basis.ValidateSculptReadback(offsets, fitted, candidate, token);
                    if (!isBody && (!draft.Dental.IsEmpty || !draft.Eyes.IsEmpty))
                    {
                        var before = source.Evaluate(source.NeutralControls());
                        var after = candidate.Evaluate(candidate.NeutralControls());
                        if (!draft.Dental.IsEmpty)
                        {
                            var teeth = SculptDentition.Create(source, before, token) ?? throw new InvalidDataException("无法对应原稿牙列。");
                            teeth.ValidateReadback(before, after, draft.Dental);
                        }
                        if (!draft.Eyes.IsEmpty)
                        {
                            var eyes = SculptEyeFit.Create(source, before, basis, new(before, basis, 0, token), token)
                                ?? throw new InvalidDataException("无法对应原稿眼部绑定。");
                            eyes.ValidateReadback(before, after, draft.Eyes, fitted);
                        }
                    }
                    if (check.Issue.Pose != SculptBindingPose.None)
                        corrections.Add(new(donor.Entry, isBody, check.Issue, fitMm));
                    return candidate;
                }
                catch
                {
                    candidate?.Dispose();
                    DnaDocument.DeleteScratch(path);
                    throw;
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            throw new FusionSculptException(donor.Entry, error);
        }
        finally
        {
            boundHead?.Dispose();
            boundBody?.Dispose();
        }
    }
}
