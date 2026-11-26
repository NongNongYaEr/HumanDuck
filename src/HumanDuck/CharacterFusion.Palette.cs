using System.Numerics;

namespace HumanDuck;

internal sealed partial class CharacterFusion
{
    private sealed record AdditionalSource(OpenedLibraryCharacter Opened, Scene Face, Scene? Body,
        (Vector3 Center, float Top) HeadCollar, float BodyCollar);

    private readonly AdditionalSource[] additionalSources;
    internal int SourceCount => (third is null ? 2 : 3) + additionalSources.Length;
    internal LibraryCharacter[] AllSources =>
        [first.Entry, second.Entry, .. third is null ? Array.Empty<LibraryCharacter>() : new[] { third.Entry },
            .. additionalSources.Select(source => source.Opened.Entry)];

    private FusionDonor[]? AdditionalDonors => additionalSources.Length == 0 ? null :
        additionalSources.Select(source => new FusionDonor(source.Opened.Entry.Id, source.Opened.Entry.Revision)).ToArray();

    internal bool[] CanBlendSources(bool body)
    {
        var available = new bool[SourceCount];
        available[0] = available[1] = true;
        if (third is not null)
            available[2] = !body || CanUseThirdBody;
        for (int index = 0; index < additionalSources.Length; index++)
            available[index + 3] = !body || additionalSources[index].Body is not null;
        return available;
    }

    private AdditionalSource PrepareAdditional(OpenedLibraryCharacter donor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Scene face;
        try
        {
            first.Head.ValidateFusionWith(donor.Head, token);
            face = donor.Head.EvaluateNeutralWithoutWardrobe();
            EnsureSceneLayout(faceA, face);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException($"预设「{donor.Entry.Name}」无法加入此底模。{error.Message}", error);
        }
        Scene? body = null;
        float bodyCollar = 0;
        try
        {
            first.Character.Body.ValidateFusionWith(donor.Character.Body, token);
            var compatible = donor.Character.NeutralBody;
            EnsureSceneLayout(bodyA, compatible);
            bodyCollar = WholeCharacter.BodyCollarBottom(compatible, token);
            body = compatible;
        }
        catch (InvalidDataException)
        {
            // Face-compatible sources can be assigned to head regions alone.
        }
        return new(donor, face, body, WholeCharacter.HeadCollar(face, token), bodyCollar);
    }

    private FusionPalette? ActivePalette(FusionRatios ratios) => ratios.Palette is { } palette &&
        Enumerable.Range(3, additionalSources.Length).Any(index => palette.Uses(index, false) || palette.Uses(index, true))
        ? palette : null;

    private Scene[] ActiveSurfaces(FusionPalette palette, bool body) => additionalSources.Where((source, index) =>
        palette.Uses(index + 3, body)).Select(source => body ? source.Body! : source.Face).ToArray();

    private void ValidatePalette(FusionPalette palette)
    {
        if (!palette.IsValid(SourceCount))
            throw new InvalidDataException("来源数量与融合配比不一致。");
        var availability = CanBlendSources(body: true);
        for (int index = 0; index < availability.Length; index++)
            if (!availability[index] && palette.Uses(index, body: true))
                throw new InvalidDataException($"预设「{AllSources[index].Name}」可用于头部。它的身体拓扑或绑定与底模不兼容。");
    }

    private FusionDnaPalette BuildPalette(FusionPalette palette, bool body)
    {
        var shape = palette.Shape;
        var skeleton = palette.Skeleton;
        var regions = (body ? BodyControls.PaletteVolumes() : FaceControls.PaletteVolumes())
            .Where(region => shape.HasOverride(region.Handle) || skeleton?.HasOverride(region.Handle) == true).ToArray();
        var docs = new DnaDocument?[SourceCount];
        var collars = new FusionPaletteCollar[docs.Length];
        docs[0] = body ? first.Character.Body : first.Head;
        docs[1] = body ? second.Character.Body : second.Head;
        collars[0] = new(body ? bodyCollarA : collarA.Top, Vector3.Zero);
        collars[1] = new(body ? bodyCollarB : collarB.Top, collarB.Center - collarA.Center);
        if (third is not null)
        {
            docs[2] = body ? bodyC is null ? null : third.Character.Body : third.Head;
            collars[2] = new(body ? bodyCollarC : collarC.Top, collarC.Center - collarA.Center);
        }
        for (int index = 0; index < additionalSources.Length; index++)
        {
            var donor = additionalSources[index];
            docs[index + 3] = body ? donor.Body is null ? null : donor.Opened.Character.Body : donor.Opened.Head;
            collars[index + 3] = new(body ? donor.BodyCollar : donor.HeadCollar.Top,
                donor.HeadCollar.Center - collarA.Center);
        }
        var shapeWeights = Weights(shape);
        var skeletonWeights = skeleton is null ? null : Weights(skeleton);
        if (skeletonWeights is not null && skeletonWeights.AsSpan().SequenceEqual(shapeWeights))
            skeletonWeights = null;
        return new(docs, collars, regions.Select(item => item.Volume).ToArray(), shapeWeights, skeletonWeights);

        float[] Weights(FusionPaletteTrack track)
        {
            var values = new float[(2 + regions.Length) * docs.Length];
            Write(0, track.Default(body));
            Write(1, track.Body);
            for (int index = 0; index < regions.Length; index++)
                Write(index + 2, track.At(regions[index].Handle));
            return values;

            void Write(int row, FusionPercentages mix)
            {
                for (int source = 0; source < docs.Length; source++)
                    values[row * docs.Length + source] = mix[source] * .01f;
            }
        }
    }
}
