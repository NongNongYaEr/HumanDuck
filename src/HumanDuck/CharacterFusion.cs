using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal enum FusionBlendMode { Both, Shape, Skeleton }

internal readonly record struct FusionSkeletonWeights(FusionMix Face, FusionMix Body,
    FusionFaceWeights Regions, FusionFaceWeights ThirdRegions, FusionBodyWeights BodyRegions)
{
    internal FusionRatios ToRatios() =>
        new(Face.Second, Body.Second, Regions, Face.Third, ThirdRegions, Body.Third, BodyRegions);

    internal static FusionSkeletonWeights FromRatios(FusionRatios track) =>
        new(track.FaceMix, track.BodyMix, track.Regions, track.ThirdRegions, track.BodyRegions);
}

internal readonly record struct FusionRatios(int Face, int Body, FusionFaceWeights Regions = default,
    int ThirdFace = 0, FusionFaceWeights ThirdRegions = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ThirdBody = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] FusionBodyWeights BodyRegions = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionSkeletonWeights? Skeleton = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionPalette? Palette = null)
{
    private static readonly FusionRegion[] FaceRegions = Enum.GetValues<FusionRegion>();
    private static readonly FusionBodyRegion[] FigureRegions = Enum.GetValues<FusionBodyRegion>();
    internal bool HasIndependentTracks => Palette?.Skeleton is not null || Skeleton.HasValue;
    internal bool IsValid => Palette is { } palette ? palette.Shape?.Head is { } head && palette.IsValid(head.Count) :
        IsValidTrack && (Skeleton is not { } other || other.ToRatios().IsValidTrack);
    internal bool IsBaseOnly => Palette is { } palette ? palette.IsBase :
        IsBaseOnlyTrack && (Skeleton is not { } other || other.ToRatios().IsBaseOnlyTrack);
    private bool IsBaseOnlyTrack
    {
        get
        {
            if (FaceMix != default || BodyMix != default)
                return false;
            foreach (var region in FaceRegions)
                if (MixAt(region) != default)
                    return false;
            foreach (var region in FigureRegions)
                if (MixAt(region) != default)
                    return false;
            return true;
        }
    }

    private bool IsValidTrack
    {
        get
        {
            if (!BodyMix.IsValid || !FaceMix.IsValid)
                return false;
            foreach (var region in FaceRegions)
                if (!MixAt(region).IsValid)
                    return false;
            foreach (var region in FigureRegions)
                if (!MixAt(region).IsValid)
                    return false;
            return true;
        }
    }
    internal bool UsesThird => UsesFaceThird || UsesBodyThird || (Skeleton is { } other && other.ToRatios().UsesThird);
    internal bool UsesBodyThird
    {
        get
        {
            if (ThirdBody > 0)
                return true;
            foreach (var region in FigureRegions)
                if (MixAt(region).Third > 0)
                    return true;
            return false;
        }
    }
    internal bool UsesThirdForHead => UsesFaceThird || ThirdBody > 0;
    private bool UsesFaceThird
    {
        get
        {
            if (ThirdFace > 0)
                return true;
            foreach (var region in FaceRegions)
                if (MixAt(region).Third > 0)
                    return true;
            return false;
        }
    }
    internal int At(FusionRegion region) => Regions.At(region) ?? Face;
    internal FusionMix MixAt(FusionRegion region) => new(At(region), ThirdRegions.At(region) ?? ThirdFace);
    internal FusionMix FaceMix => new(Face, ThirdFace);
    internal FusionMix BodyMix => new(Body, ThirdBody);
    internal FusionMix MixAt(FusionBodyRegion region) => BodyRegions.At(region) ?? BodyMix;

    internal FusionRatios ForMode(FusionBlendMode mode) =>
        mode == FusionBlendMode.Skeleton && Skeleton is { } other ? other.ToRatios() : this with { Skeleton = null };

    internal FusionRatios EditTracks(FusionBlendMode mode, Func<FusionRatios, FusionRatios> edit)
    {
        var shape = ForMode(FusionBlendMode.Shape);
        var joints = ForMode(FusionBlendMode.Skeleton);
        if (mode == FusionBlendMode.Both && shape == joints)
            return edit(shape);
        if (mode != FusionBlendMode.Skeleton)
            shape = edit(shape);
        if (mode != FusionBlendMode.Shape)
            joints = edit(joints);
        return shape with { Skeleton = shape == joints ? null : FusionSkeletonWeights.FromRatios(joints) };
    }

    internal FusionRatios WithRegion(FusionRegion region, FusionMix mix) => this with
    {
        Regions = Regions.Set(region, mix.Second == Face && Regions.LegacyAt(region) is null ? null : mix.Second),
        ThirdRegions = ThirdRegions.Set(region, mix.Third == ThirdFace && ThirdRegions.LegacyAt(region) is null ? null : mix.Third)
    };

    internal FusionRatios Blend(FusionRegion? region, Vector3 target, float amount, bool symmetric = false)
    {
        if (region is { } point)
        {
            var result = WithRegion(point, MixAt(point).Toward(target, amount));
            var mirror = FusionFace.Mirror(point);
            return symmetric && mirror != point
                ? result.WithRegion(mirror, MixAt(mirror).Toward(target, amount)) : result;
        }
        var baseline = FaceMix.Toward(target, amount);
        var next = this with { Face = baseline.Second, ThirdFace = baseline.Third, Regions = default, ThirdRegions = default };
        foreach (var pointRegion in FaceRegions)
            next = next.WithRegion(pointRegion, MixAt(pointRegion).Toward(target, amount));
        return next;
    }

    internal FusionRatios WithRegion(FusionBodyRegion region, FusionMix mix) =>
        this with { BodyRegions = BodyRegions.Set(region, mix == BodyMix ? null : mix) };

    internal FusionRatios BlendBody(FusionBodyRegion? region, Vector3 target, float amount, bool symmetric = false)
    {
        if (region is { } point)
        {
            var result = WithRegion(point, MixAt(point).Toward(target, amount));
            var mirror = FusionBody.Mirror(point);
            return symmetric && mirror != point
                ? result.WithRegion(mirror, MixAt(mirror).Toward(target, amount)) : result;
        }
        var baseline = BodyMix.Toward(target, amount);
        var next = this with { Body = baseline.Second, ThirdBody = baseline.Third, BodyRegions = default };
        foreach (var pointRegion in FigureRegions)
            next = next.WithRegion(pointRegion, MixAt(pointRegion).Toward(target, amount));
        return next;
    }
}

internal readonly record struct FusionMix(int Second, int Third)
{
    internal int First => 100 - Second - Third;
    internal bool IsValid => Second is >= 0 and <= 100 && Third is >= 0 and <= 100 && First >= 0;

    internal FusionMix Toward(Vector3 target, float amount)
    {
        int b = (int)MathF.Round(Second * (1 - amount) + 100 * target.Y * amount);
        int c = (int)MathF.Round(Third * (1 - amount) + 100 * target.Z * amount);
        return new(b, Math.Min(c, 100 - b));
    }
}

internal enum FusionFraming { Whole, Face, Neck }
internal enum FusionHeadView { Front, Left, Right, Rear, Top, LowerJaw }

internal readonly record struct FusionPreviewPose(FitCheckPose Expression, int HeadTurn)
{
    internal BodyPose Body => new(0, 0, 0, 0, 0, 0, HeadTurn);

    internal float[] Controls(DnaDocument head)
    {
        var values = head.NeutralControls();
        (string[] Names, float Strength) preset = Expression switch
        {
            FitCheckPose.Blink => (["CTRL_L_eye_blink.ty", "CTRL_R_eye_blink.ty"], 1),
            FitCheckPose.Jaw => (["CTRL_C_jaw.ty"], .8f),
            FitCheckPose.Smile => (["CTRL_L_mouth_cornerPull.ty", "CTRL_R_mouth_cornerPull.ty"], .8f),
            _ => ([], 0)
        };
        foreach (string name in preset.Names)
        {
            int index = Array.FindIndex(head.Metadata.Controls, channel => channel.Name == name && channel.Maximum > 0);
            if (index < 0)
                throw new InvalidDataException($"当前模板缺少同步表情所需的控制器 {name}。");
            values[index] = head.Metadata.Controls[index].Maximum * preset.Strength;
        }
        return values;
    }

    internal static string Name(FitCheckPose pose) => pose switch
    {
        FitCheckPose.Blink => "闭眼",
        FitCheckPose.Jaw => "张嘴",
        FitCheckPose.Smile => "微笑",
        _ => "中性"
    };
}

internal sealed record FusionDonorRevisions(Guid First, Guid Second, Guid? Third);
internal sealed record FusionDonor(Guid Id, Guid Revision);
internal sealed record FusionDirectionLayout(Guid[]? Head, Guid[]? Body);

internal sealed record FusionOrigin(Guid First, Guid Second, FusionRatios Ratios, Guid? Third = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionDonorRevisions? DonorRevisions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EmbeddedBase = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionDonor[]? Additional = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionDirectionLayout? Directions = null)
{
    internal bool IsValid => First != Guid.Empty && Second != Guid.Empty && First != Second && Ratios.IsValid &&
        (Third is { } third ? third != Guid.Empty && third != First && third != Second : !Ratios.UsesThird) &&
        (DonorRevisions is not { } revisions ? !EmbeddedBase :
            revisions.First != Guid.Empty && revisions.Second != Guid.Empty && revisions.Third != Guid.Empty &&
            revisions.Third.HasValue == Third.HasValue) && HasValidPalette;

    private bool HasValidPalette
    {
        get
        {
            if (Additional is not { Length: > 0 } donors)
                return Ratios.Palette is null;
            return Third.HasValue && DonorRevisions is not null && Ratios.Palette?.IsValid(3 + donors.Length) == true &&
                donors.All(donor => donor is not null && donor.Id != Guid.Empty && donor.Revision != Guid.Empty &&
                    donor.Id != First && donor.Id != Second && donor.Id != Third) &&
                donors.Select(donor => donor.Id).Distinct().Count() == donors.Length;
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionThird(float Face, float Collar, Vector3 NeckDelta);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionShape(float Shape, float Body, float CollarA, float CollarB, Vector3 NeckDelta)
{
    internal float NeckBlend(Vector3 first, Vector3 second, bool hasRegions, float? thirdAboveCollar)
    {
        if (!hasRegions && Shape == Body)
            return 1;
        // Match the neutral joint and mesh transition in the DNA writer. Scene coordinates are metres.
        float aboveCollar = MathF.Min(first.Y - CollarA, second.Y - CollarB);
        if (thirdAboveCollar is { } third)
            aboveCollar = MathF.Min(aboveCollar, third);
        return Taper(aboveCollar);
    }

    internal static float Taper(float distance)
    {
        float t = Math.Clamp((distance - .004f) / .055f, 0, 1);
        return t * t * (3 - 2 * t);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct FusionTrack(FusionShape Shape, FusionThird Third, float CollarThird, uint UsesThird);

internal sealed record FusionComponentTracks(FusionTrack Shape, FusionInfluence[] ShapeRegions,
    FusionTrack Skeleton, FusionInfluence[] SkeletonRegions, Vector3 CollarTransfer);

internal sealed record FusedCharacter(DnaDocument Head, WholeCharacter Character, Scene Face, Scene Preview) : IDisposable
{
    public void Dispose()
    {
        Character.Dispose();
        Head.Dispose();
    }
}

internal sealed partial class CharacterFusion : IDisposable
{
    private readonly OpenedLibraryCharacter first, second;
    private readonly OpenedLibraryCharacter? third;
    private readonly Scene faceA, faceB, bodyA, bodyB;
    private readonly Scene? faceC, bodyC;
    private readonly (Vector3 Center, float Top) collarA, collarB;
    private readonly (Vector3 Center, float Top) collarC;
    private readonly float bodyCollarA, bodyCollarB, bodyCollarC;
    private readonly FrameBounds wholeBounds, headBounds, featureBounds, neckBounds;

    private readonly record struct FrameBounds(Vector3 Minimum, Vector3 Maximum)
    {
        internal FrameBounds Include(Vector3 minimum, Vector3 maximum) =>
            new(Vector3.Min(Minimum, minimum), Vector3.Max(Maximum, maximum));
    }
    private FusedCharacter? previewBinding;
    internal Scene SourceA { get; }
    internal Scene SourceB { get; }
    internal DnaDocument HeadRig => first.Head;
    internal DnaDocument BodyRig => first.Character.Body;
    internal FusionFace FaceControls { get; }
    internal FusionBody BodyControls { get; }
    internal FusionBaseSnapshot? EmbeddedBase { get; }
    internal bool CanUseThirdBody => bodyC is not null;
    internal (LibraryCharacter First, LibraryCharacter Second, LibraryCharacter? Third) SourceEntries =>
        (first.Entry, second.Entry, third?.Entry);
    internal string FirstName => first.Entry.Name;
    internal string SecondName => second.Entry.Name;
    internal string? ThirdName => third?.Entry.Name;
    internal string ResultName => string.Join(" × ", AllSources.Select(entry => entry.Name));
    internal bool NeedsSettledLook => first.Head.WardrobeAppearance is { IsEmpty: false } ||
        first.Head.MaterialMaps is { IsActive: true } ||
        first.Head.SurfaceAppearance is { } surface && surface != SurfaceAppearance.Default;

    private CharacterFusion(OpenedLibraryCharacter first, OpenedLibraryCharacter second, OpenedLibraryCharacter? third,
        IReadOnlyList<OpenedLibraryCharacter> additional, FusionBaseSnapshot? embeddedBase, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        this.first = first;
        this.second = second;
        this.third = third;
        EmbeddedBase = embeddedBase;
        progress.Report(new(72, "校验面部拓扑、蒙皮和控制器"));
        first.Head.ValidateFusionWith(second.Head, token);
        if (third is not null)
            first.Head.ValidateFusionWith(third.Head, token);
        progress.Report(new(82, "校验身体拓扑、蒙皮和骨骼"));
        first.Character.Body.ValidateFusionWith(second.Character.Body, token);
        (faceA, bodyA) = first.Character.EvaluateWardrobePose(first.Head, first.Head.NeutralControls(), default,
            first.Head.WardrobeAppearance, token);
        (faceB, bodyB) = second.Character.EvaluateWardrobePose(second.Head, second.Head.NeutralControls(), default,
            second.Head.WardrobeAppearance, token);
        collarA = WholeCharacter.HeadCollar(faceA, token);
        collarB = WholeCharacter.HeadCollar(faceB, token);
        bodyCollarA = WholeCharacter.BodyCollarBottom(bodyA, token);
        bodyCollarB = WholeCharacter.BodyCollarBottom(bodyB, token);
        EnsureSceneLayout(faceA, faceB);
        EnsureSceneLayout(bodyA, bodyB);
        if (third is not null)
        {
            faceC = third.Head.EvaluateNeutralWithoutWardrobe();
            collarC = WholeCharacter.HeadCollar(faceC, token);
            EnsureSceneLayout(faceA, faceC);
            try
            {
                first.Character.Body.ValidateFusionWith(third.Character.Body, token);
                var candidate = third.Character.NeutralBody;
                EnsureSceneLayout(bodyA, candidate);
                bodyCollarC = WholeCharacter.BodyCollarBottom(candidate, token);
                bodyC = candidate;
            }
            catch (InvalidDataException)
            {
                // A face-compatible preset remains available for facial fusion.
            }
        }
        FaceControls = new(faceA, faceB, first.Head, second.Head);
        BodyControls = new(faceA, faceB, bodyA, bodyB, first.Head, first.Character.Body, FaceControls.UsesTemplateVertices,
            bodyCollarA, bodyCollarB, token);
        SourceA = WholeCharacter.Assemble(faceA, bodyA);
        SourceB = WholeCharacter.Assemble(faceB, bodyB);
        additionalSources = additional.Select(donor => PrepareAdditional(donor, token)).ToArray();
        var whole = new FrameBounds(SourceA.Minimum, SourceA.Maximum);
        var head = new FrameBounds(faceA.Minimum, faceA.Maximum);
        var features = FeatureBounds(faceA);
        var neck = new FrameBounds(collarA.Center, collarA.Center);
        IncludeSource(faceB, bodyB, collarB.Center);
        if (faceC is not null)
            IncludeSource(faceC, bodyC, collarC.Center);
        foreach (var source in additionalSources)
            IncludeSource(source.Face, source.Body, source.HeadCollar.Center);
        (wholeBounds, headBounds, featureBounds, neckBounds) = (whole, head, features, neck);

        void IncludeSource(Scene face, Scene? body, Vector3 collar)
        {
            token.ThrowIfCancellationRequested();
            head = head.Include(face.Minimum, face.Maximum);
            var bounds = FeatureBounds(face);
            features = features.Include(bounds.Minimum, bounds.Maximum);
            whole = whole.Include(face.Minimum, face.Maximum);
            if (body is not null)
                whole = whole.Include(body.Minimum, body.Maximum);
            neck = neck.Include(collar, collar);
        }
    }

    internal FusionRatios StartingRatios(FusionRatios? restored = null)
    {
        FusionRatios ratios = restored ?? (EmbeddedBase is null ? new(50, 50) : default(FusionRatios));
        return SourceCount > 3 ? FusionPalette.Read(ratios, SourceCount).ToRatios() : ratios;
    }

    internal static CharacterFusion Read(CharacterLibrary library, Guid firstId, Guid secondId, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress, Guid? thirdId = null,
        FusionDonorRevisions? expectedDonors = null, FusionBaseSnapshot? embeddedBase = null,
        IReadOnlyList<FusionDonor>? additional = null, DnaDocument? resumedAppearance = null)
    {
        if (firstId == secondId || thirdId == firstId || thirdId == secondId)
            throw new InvalidDataException("请选择不同的人物进行融合。");
        if (embeddedBase is not null && (firstId == Guid.Empty || secondId == Guid.Empty || thirdId == Guid.Empty ||
            embeddedBase.Entry.Id != firstId || expectedDonors is not { } revisions ||
            revisions.First != embeddedBase.Entry.Revision || revisions.First == Guid.Empty ||
            revisions.Second == Guid.Empty || revisions.Third == Guid.Empty || revisions.Third.HasValue != thirdId.HasValue))
            throw new InvalidDataException("混合底稿与记录的来源版本不匹配。");
        OpenedLibraryCharacter? first = null, second = null, third = null;
        var extra = new List<OpenedLibraryCharacter>();
        var corrections = new List<FusionSculptCorrection>();
        try
        {
            first = embeddedBase is null
                ? library.Read(firstId, scratch, token, new Stage(progress, 0, 23, "读取人物 A"))
                : library.ReadFusionBase(embeddedBase, scratch, token, new Stage(progress, 0, 23, "读取当前人物底稿"));
            if (embeddedBase is not null && first.Entry.Id != firstId)
                throw new InvalidDataException("混合底稿与记录的来源不匹配。");
            CheckRevision(first, expectedDonors?.First, "A");
            second = library.Read(secondId, scratch, token, new Stage(progress, 24, thirdId.HasValue ? 47 : 71, "读取人物 B"));
            CheckRevision(second, expectedDonors?.Second, "B");
            if (thirdId is { } id)
            {
                third = library.Read(id, scratch, token, new Stage(progress, 48, 71, "读取人物 C"));
                CheckRevision(third, expectedDonors?.Third, "C");
            }
            if (additional is { Count: > 0 })
            {
                if (thirdId is null)
                    throw new InvalidDataException("多来源记录缺少第三个来源。");
                var ids = new HashSet<Guid> { firstId, secondId, thirdId.Value };
                foreach (var donor in additional)
                {
                    if (donor.Id == Guid.Empty || donor.Revision == Guid.Empty || !ids.Add(donor.Id))
                        throw new InvalidDataException("请为多来源融合选择不同的有效人物。");
                    var opened = library.Read(donor.Id, scratch, token, new Stage(progress, 52, 71, $"读取来源 {ids.Count}"));
                    extra.Add(opened);
                    CheckRevision(opened, donor.Revision, ids.Count.ToString());
                }
            }
            first = PrepareSculptDonor(first, scratch, corrections, token, progress);
            second = PrepareSculptDonor(second, scratch, corrections, token, progress);
            if (third is not null)
                third = PrepareSculptDonor(third, scratch, corrections, token, progress);
            for (int i = 0; i < extra.Count; i++)
                extra[i] = PrepareSculptDonor(extra[i], scratch, corrections, token, progress);
            if (resumedAppearance is not null)
                first.Head.CopyAppearanceFrom(resumedAppearance);
            var session = new CharacterFusion(first, second, third, extra, embeddedBase, token, progress)
            {
                SculptCorrections = corrections.ToArray()
            };
            first = second = third = null;
            extra.Clear();
            return session;
        }
        finally
        {
            first?.Dispose();
            second?.Dispose();
            third?.Dispose();
            foreach (var donor in extra)
                donor.Dispose();
        }

        static void CheckRevision(OpenedLibraryCharacter donor, Guid? expected, string slot)
        {
            if (expected is { } revision && donor.Entry.Revision != revision)
                throw new InvalidDataException($"来源 {slot}「{donor.Entry.Name}」已有新版本。请从人物库重新选择融合来源。");
        }
    }

    internal Scene Preview(FusionRatios ratios, CancellationToken token)
    {
        ValidateRatios(ratios);
        if (IsUnchangedBase(ratios))
        {
            token.ThrowIfCancellationRequested();
            return SourceA;
        }
        if (ActivePalette(ratios) is { } palette)
        {
            var head = WithFusionVertices(faceA, first.Head.PreviewPalette(BuildPalette(palette, body: false), token));
            var figure = WithFusionVertices(bodyA, first.Character.Body.PreviewPalette(BuildPalette(palette, body: true), token));
            return WholeCharacter.Assemble(head, figure) with { IsUnboundFusionPreview = true };
        }
        ratios = ratios.Palette?.ToLegacy() ?? ratios;
        var headTracks = BuildTracks(ratios, head: true);
        var bodyTracks = BuildTracks(ratios, head: false);
        var face = headTracks is null
            ? Blend(faceA, faceB, FaceShape(ratios), token, FaceControls.Influences(ratios),
                ratios.UsesThirdForHead ? faceC : null, ThirdShape(ratios), ratios.ThirdBody * .01f)
            : WithFusionVertices(faceA, first.Head.PreviewFusionTracks(second.Head, third?.Head, headTracks, token));
        var body = bodyTracks is null
            ? Blend(bodyA, bodyB, BodyShape(ratios), token, BodyControls.Influences(ratios), ratios.UsesBodyThird ? bodyC : null,
                ThirdBodyShape(ratios), ratios.ThirdBody * .01f, bodyRegions: true)
            : WithFusionVertices(bodyA, first.Character.Body.PreviewFusionTracks(second.Character.Body,
                bodyC is null ? null : third?.Character.Body, bodyTracks, token));
        return WholeCharacter.Assemble(face, body) with { IsUnboundFusionPreview = true };
    }

    internal bool IsUnchangedBase(FusionRatios ratios) => EmbeddedBase is not null && ratios.IsBaseOnly;

    internal bool HasPreviewBinding(FusionRatios ratios) => previewBinding?.Character.Fusion?.Ratios == ratios;

    internal Scene PreviewResult(FusionRatios ratios, FusionPreviewPose pose, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress, bool fitLook = false, bool bindBones = false)
    {
        if (IsUnchangedBase(ratios))
        {
            token.ThrowIfCancellationRequested();
            return pose == default ? SourceA : PreviewPose(first.Head, first.Character, pose, token);
        }
        bool bound = HasPreviewBinding(ratios);
        if (pose == default && !bound && !bindBones && !(fitLook && NeedsSettledLook))
            return Preview(ratios, token);
        if (!bound)
        {
            var next = Commit(ratios, scratch, token, progress);
            previewBinding?.Dispose();
            previewBinding = next;
        }
        var result = previewBinding!;
        if (pose == default)
            return result.Preview;
        return PreviewPose(result.Head, result.Character, pose, token);
    }

    private static Scene PreviewPose(DnaDocument head, WholeCharacter character, FusionPreviewPose pose, CancellationToken token)
    {
        var (face, body) = character.EvaluateWardrobePose(head, pose.Controls(head), pose.Body, head.WardrobeAppearance, token);
        return WholeCharacter.Assemble(face, body);
    }

    internal (Scene First, Scene Second) PreviewSources(FusionPreviewPose pose, CancellationToken token)
    {
        if (pose == default)
            return (SourceA, SourceB);
        var a = first.Character.Evaluate(first.Head, pose.Controls(first.Head), pose.Body).Preview;
        token.ThrowIfCancellationRequested();
        var b = second.Character.Evaluate(second.Head, pose.Controls(second.Head), pose.Body).Preview;
        return (a, b);
    }

    internal FusedCharacter TakeResult(FusionRatios ratios, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        if (!HasPreviewBinding(ratios))
            return Commit(ratios, scratch, token, progress);
        var result = previewBinding!;
        previewBinding = null;
        return result;
    }

    internal Camera Frame(FusionFraming framing, Size size, CameraLens lens = default)
    {
        var (minimum, maximum) = framing switch
        {
            FusionFraming.Face => featureBounds,
            FusionFraming.Neck => new FrameBounds(neckBounds.Minimum - new Vector3(.10f, .08f, .035f),
                neckBounds.Maximum + new Vector3(.10f, .10f, .10f)),
            _ => wholeBounds
        };
        var framed = Camera.FrameFront(minimum, maximum, size, lens: lens);
        // Leave room below the chin for the fusion controls.
        return framing == FusionFraming.Face ? framed with
        {
            Target = framed.Target - Vector3.UnitY * .010f,
            Distance = framed.Distance * 1.12f
        } : framed;
    }

    internal Camera FrameHead(FusionHeadView view, Size size, CameraLens lens = default)
    {
        if (view == FusionHeadView.Front)
            return Frame(FusionFraming.Face, size, lens);
        var (minimum, maximum) = headBounds;
        minimum.Y += (maximum.Y - minimum.Y) * .38f;
        var center = (minimum + maximum) / 2;
        var half = (maximum - minimum) / 2;
        float horizontal = MathF.Max(half.X, half.Z);
        half.X = half.Z = horizontal;
        if (view == FusionHeadView.Top)
            half.Y = MathF.Max(half.Y, horizontal);
        var camera = Camera.FrameFront(center - half, center + half, size, lens: lens);
        return view switch
        {
            FusionHeadView.Left => camera with { Yaw = -MathF.PI / 2 },
            FusionHeadView.Right => camera with { Yaw = MathF.PI / 2 },
            FusionHeadView.Rear => camera with { Yaw = MathF.PI },
            FusionHeadView.LowerJaw => camera with { Pitch = -.82f, Yaw = .42f },
            _ => camera with { Pitch = 1.48f }
        };
    }

    private static FrameBounds FeatureBounds(Scene face)
    {
        float height = face.Maximum.Y - face.Minimum.Y;
        float lower = face.Minimum.Y + height * .47f;
        float upper = face.Minimum.Y + height * .93f;
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var vertex in face.Vertices)
        {
            var p = vertex.Position;
            if (p.Y < lower || p.Y > upper)
                continue;
            minimum = Vector3.Min(minimum, p);
            maximum = Vector3.Max(maximum, p);
        }
        if (!float.IsFinite(minimum.X))
            return new(face.Minimum, face.Maximum);
        minimum.Z += (maximum.Z - minimum.Z) * .60f;
        return new(minimum, maximum);
    }

    internal FusedCharacter Commit(FusionRatios ratios, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        ValidateRatios(ratios);
        var storedRatios = additionalSources.Length == 0 ? ratios : FusionPalette.Read(ratios, SourceCount).ToRatios();
        var palette = ActivePalette(ratios);
        ratios = ratios.Palette?.ToLegacy() ?? ratios;
        DnaDocument? head = null, body = null;
        WholeCharacter? character = null;
        var files = new List<string>(3);
        try
        {
            progress.Report(new(4, "融合头部几何、关节和表情形态"));
            string faceFile = Scratch();
            float collarThird = ratios.ThirdBody * .01f;
            var headTracks = BuildTracks(ratios, head: true);
            var headStage = new Stage(progress, 4, 53, "融合头部几何、关节和表情形态");
            if (palette is not null)
                first.Head.FusePalette(BuildPalette(palette, body: false), faceFile, token, headStage);
            else if (headTracks is not null)
                first.Head.FuseTracks(second.Head, third?.Head, headTracks, faceFile, token, headStage);
            else
                first.Head.FuseWith(second.Head, FaceShape(ratios), faceFile, token, headStage, FaceControls.Influences(ratios),
                    ratios.UsesThirdForHead ? third?.Head : null, ThirdShape(ratios), collarThird > 0 ? collarThird : null);
            head = DnaDocument.Open(faceFile, ownsSource: true);
            head.CopyAppearanceFrom(first.Head);
            files.Remove(faceFile);
            progress.Report(new(55, "融合身体几何和关节"));
            string bodyFile = Scratch();
            var bodyTracks = BuildTracks(ratios, head: false);
            var bodyStage = new Stage(progress, 55, 77, "融合身体几何和关节");
            if (palette is not null)
                first.Character.Body.FusePalette(BuildPalette(palette, body: true), bodyFile, token, bodyStage);
            else if (bodyTracks is not null)
                first.Character.Body.FuseTracks(second.Character.Body, bodyC is null ? null : third?.Character.Body,
                    bodyTracks, bodyFile, token, bodyStage);
            else
            {
                var bodyRegions = BodyControls.Influences(ratios);
                first.Character.Body.FuseWith(second.Character.Body, BodyShape(ratios), bodyFile, token, bodyStage, bodyRegions,
                    ratios.UsesBodyThird ? third?.Character.Body : null, ThirdBodyShape(ratios),
                    bodyRegions.Length != 0 || ratios.UsesBodyThird ? collarThird : null);
            }
            body = DnaDocument.OpenBody(bodyFile, ownsSource: true);
            files.Remove(bodyFile);
            progress.Report(new(78, "重读融合 DNA 并核对头颈接缝"));
            var face = head.EvaluateWardrobe(head.NeutralControls(), head.WardrobeAppearance, token);
            var figure = body.Evaluate(body.NeutralControls());
            var skeleton = ratios.ForMode(FusionBlendMode.Skeleton);
            CheckSurface(faceA, faceB, face, token, ratios.UsesThirdForHead || skeleton.UsesThirdForHead ? faceC : null,
                palette is null ? null : ActiveSurfaces(palette, body: false));
            CheckSurface(bodyA, bodyB, figure, token, ratios.UsesBodyThird || skeleton.UsesBodyThird ? bodyC : null,
                palette is null ? null : ActiveSurfaces(palette, body: true));
            float gap = WholeCharacter.SeamGapMm(figure, face, token);
            if (!float.IsFinite(gap))
                throw new InvalidDataException("融合结果的头颈接缝无效。");
            if (gap > WholeCharacter.SeamToleranceMm)
            {
                string seamFile = Scratch();
                character = WholeCharacter.FitSeam(head, body, null, seamFile, token,
                    new Stage(progress, 79, 95, "重新对齐头颈接缝"), []);
                files.Remove(seamFile);
            }
            else
            {
                character = new WholeCharacter(body, figure, null, gap, gap);
                body = null;
            }
            character.Fusion = new(first.Entry.Id, second.Entry.Id, storedRatios, third?.Entry.Id,
                new(first.Entry.Revision, second.Entry.Revision, third?.Entry.Revision), EmbeddedBase is not null,
                AdditionalDonors);
            character.FusionBase = EmbeddedBase;
            var dressed = character.Body.AttachBodyWardrobe(character.WithBodyAppearance(
                character.NeutralBody, face.Surface, face.MaterialMaps),
                head.WardrobeAppearance, null, token);
            var preview = WholeCharacter.Assemble(face, dressed);
            token.ThrowIfCancellationRequested();
            var result = new FusedCharacter(head, character, face, preview);
            head = null;
            character = null;
            return result;
        }
        finally
        {
            character?.Dispose();
            head?.Dispose();
            body?.Dispose();
            foreach (string file in files)
                DnaDocument.DeleteScratch(file);
        }

        string Scratch()
        {
            string file = scratch();
            files.Add(file);
            return file;
        }
    }

    private FusionShape FaceShape(FusionRatios ratios) =>
        new(ratios.Face * .01f, ratios.Body * .01f, collarA.Top, collarB.Top, collarB.Center - collarA.Center);

    private FusionThird ThirdShape(FusionRatios ratios) =>
        new(ratios.ThirdFace * .01f, collarC.Top, collarC.Center - collarA.Center);

    private FusionShape BodyShape(FusionRatios ratios)
    {
        float body = ratios.Body * .01f;
        return new(body, body, bodyCollarA, bodyCollarB, Vector3.Zero);
    }

    private FusionThird ThirdBodyShape(FusionRatios ratios) => new(ratios.ThirdBody * .01f, bodyCollarC, Vector3.Zero);

    private FusionComponentTracks? BuildTracks(FusionRatios ratios, bool head)
    {
        if (!ratios.HasIndependentTracks)
            return null;
        var shape = ratios.ForMode(FusionBlendMode.Shape);
        var skeleton = ratios.ForMode(FusionBlendMode.Skeleton);
        bool sameRegions = head
            ? shape.FaceMix == skeleton.FaceMix && shape.Regions == skeleton.Regions && shape.ThirdRegions == skeleton.ThirdRegions
            : shape.BodyRegions == skeleton.BodyRegions;
        if (shape.BodyMix == skeleton.BodyMix && sameRegions)
            return null;
        var offsetB = collarB.Center - collarA.Center;
        var offsetC = collarC.Center - collarA.Center;
        var transfer = offsetB * ((skeleton.Body - shape.Body) * .01f) +
            offsetC * ((skeleton.ThirdBody - shape.ThirdBody) * .01f);
        return new(Track(shape), Regions(shape), Track(skeleton), Regions(skeleton), transfer);

        FusionTrack Track(FusionRatios value) => head
            ? new(FaceShape(value), ThirdShape(value), value.ThirdBody * .01f, value.UsesThirdForHead ? 1u : 0)
            : new(BodyShape(value) with { NeckDelta = offsetB }, ThirdBodyShape(value) with { NeckDelta = offsetC },
                value.ThirdBody * .01f, value.UsesBodyThird ? 1u : 0);
        FusionInfluence[] Regions(FusionRatios value) => head ? FaceControls.Influences(value) : BodyControls.Influences(value);
    }

    private void ValidateRatios(FusionRatios ratios)
    {
        if (ratios.Palette is { } palette)
        {
            ValidatePalette(palette);
            return;
        }
        if (!ratios.IsValid || (ratios.UsesThird && third is null))
            throw new InvalidDataException("融合比例无效，或尚未选择预设 C。");
        if (!CanUseThirdBody && (ratios.UsesBodyThird || ratios.ForMode(FusionBlendMode.Skeleton).UsesBodyThird))
            throw new InvalidDataException("预设 C 的身体拓扑或绑定与 A 不兼容，可以继续用 C 融合脸部。");
    }

    private static Scene WithFusionVertices(Scene source, Vertex[] vertices)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var vertex in vertices)
        {
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }
        return source with { Vertices = vertices, Minimum = min, Maximum = max, FaceRig = null, BodyRig = null };
    }

    private static Scene Blend(Scene first, Scene second, FusionShape shape, CancellationToken token,
        FusionInfluence[]? regions = null, Scene? third = null, FusionThird thirdShape = default,
        float collarThird = 0, bool bodyRegions = false)
    {
        bool hasRegions = regions is { Length: > 0 };
        if (!hasRegions && third is null && shape.Shape == shape.Body)
        {
            if (shape.Body == 0)
                return first;
            if (shape.Body == 1)
                return first with { Vertices = second.Vertices, Minimum = second.Minimum, Maximum = second.Maximum,
                    FaceRig = second.FaceRig, BodyRig = second.BodyRig };
        }
        var vertices = new Vertex[first.Vertices.Length];
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        for (int i = 0; i < vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var a = first.Vertices[i];
            var b = second.Vertices[i];
            var c = third is null ? a : third.Vertices[i];
            Vector2 local = new(shape.Shape, third is null ? 0 : thirdShape.Face);
            if (hasRegions)
                local += FusionInfluence.Offset((a.Position + b.Position) / 2, regions!);
            float neck;
            if (bodyRegions)
            {
                float below = MathF.Min(shape.CollarA - a.Position.Y, shape.CollarB - b.Position.Y);
                if (third is not null)
                    below = MathF.Min(below, thirdShape.Collar - c.Position.Y);
                neck = FusionShape.Taper(below);
            }
            else
                neck = shape.NeckBlend(a.Position, b.Position, hasRegions || third is not null,
                    third is null ? null : c.Position.Y - thirdShape.Collar);
            float difference = (local.X - shape.Body) * neck;
            float ratio = shape.Body + difference;
            float changeC = (local.Y - collarThird) * neck;
            float ratioC = collarThird + changeC;
            var p = Vector3.Lerp(a.Position, b.Position, ratio) - shape.NeckDelta * difference +
                (c.Position - a.Position - thirdShape.NeckDelta) * changeC +
                (c.Position - a.Position) * collarThird;
            var n = Vector3.Lerp(a.Normal, b.Normal, ratio) + (c.Normal - a.Normal) * ratioC;
            vertices[i] = new(p, n.LengthSquared() > 1e-10f ? Vector3.Normalize(n) : a.Normal,
                Vector3.Lerp(a.Color, b.Color, ratio) + (c.Color - a.Color) * ratioC);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return first with { Vertices = vertices, Minimum = min, Maximum = max, FaceRig = null, BodyRig = null };
    }

    private static void EnsureSceneLayout(Scene a, Scene b)
    {
        if (a.Vertices.Length != b.Vertices.Length || !a.Indices.AsSpan().SequenceEqual(b.Indices) ||
            !a.Parts.SequenceEqual(b.Parts))
            throw new InvalidDataException("两个人物的预览网格顺序不一致。");
    }

    private static void CheckSurface(Scene a, Scene b, Scene result, CancellationToken token, Scene? third = null,
        Scene[]? additional = null)
    {
        EnsureSceneLayout(a, result);
        for (int i = 0; i < result.Indices.Length; i += 3)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var na = Triangle(a, i);
            var nb = Triangle(b, i);
            var next = Triangle(result, i);
            float reference = MathF.Min(na.LengthSquared(), nb.LengthSquared());
            bool consistent = Vector3.Dot(na, nb) > 0;
            bool flipped = Vector3.Dot(na, next) < 0 && Vector3.Dot(nb, next) < 0;
            if (third is not null)
            {
                var nc = Triangle(third, i);
                reference = MathF.Min(reference, nc.LengthSquared());
                consistent &= Vector3.Dot(na, nc) > 0 && Vector3.Dot(nb, nc) > 0;
                flipped &= Vector3.Dot(nc, next) < 0;
            }
            if (additional is not null)
                foreach (var donor in additional)
                {
                    var normal = Triangle(donor, i);
                    reference = MathF.Min(reference, normal.LengthSquared());
                    consistent &= Vector3.Dot(na, normal) > 0;
                    flipped &= Vector3.Dot(next, normal) < 0;
                }
            if (reference > 1e-14f && consistent && (next.LengthSquared() < reference * .0004f || flipped))
                throw new InvalidDataException("当前融合会造成局部三角面翻转或塌陷，请将改动较大的融合点往中间拉回。");
        }

        static Vector3 Triangle(Scene mesh, int i)
        {
            var p = mesh.Vertices[mesh.Indices[i]].Position;
            return Vector3.Cross(mesh.Vertices[mesh.Indices[i + 1]].Position - p,
                mesh.Vertices[mesh.Indices[i + 2]].Position - p);
        }
    }

    public void Dispose()
    {
        previewBinding?.Dispose();
        foreach (var donor in additionalSources)
            donor.Opened.Dispose();
        third?.Dispose();
        first.Dispose();
        second.Dispose();
    }

    private sealed class Stage(IProgress<ImportProgress> output, int from, int to, string label) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => output.Report(new(from + value.Percent * (to - from) / 100, label));
    }
}
