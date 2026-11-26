using System.Text.Json;

namespace HumanDuck;

internal sealed class UnrealLivePreviewSnapshot : IDisposable
{
    private readonly FileStream faceSource;
    private readonly FileStream bodySource;
    private readonly Scene neutralBody;
    private readonly MouthAppearance mouth;
    private readonly SurfaceAppearance? surface;
    private readonly MaterialOverrides? maps;
    private readonly UnrealMaterialInstances? instances;
    private readonly WardrobeAppearance? wardrobe;
    private readonly DnaDocument.NativeOutfitState? outfit;

    internal UnrealLivePreviewSnapshot(DnaDocument head, WholeCharacter character)
    {
        neutralBody = character.NeutralBody;
        mouth = head.Appearance;
        surface = head.SurfaceAppearance;
        maps = head.MaterialMaps;
        instances = head.MaterialInstances;
        wardrobe = head.WardrobeAppearance;
        outfit = head.NativeOutfitPreview;
        // A character can be replaced while its package is writing. Open the exact source files
        // up front and keep the handles readable even if their owning document deletes the paths.
        faceSource = Pin(head.Source);
        try { bodySource = Pin(character.Body.Source); }
        catch
        {
            faceSource.Dispose();
            throw;
        }
    }

    internal bool InheritUiAndSource => instances is not { Enabled: true, InheritUiAndSource: false };

    internal JsonElement? LiveAppearance => InheritUiAndSource
        ? UnrealCharacterPackage.LiveAppearance(UnrealCharacterPackage.AuthoredLashAppearance(mouth,
            UnrealCharacterPackage.ApplyAuthoredLashVariant(wardrobe?.AuthoredGrooms, mouth)), surface, maps)
        : null;

    internal Scene Prepare(string? package, string name, bool nativeFacialGrooms, Scene? savedNeutral, Func<string> scratch,
        IProgress<ImportProgress> progress, CancellationToken token)
    {
        if (package is null && savedNeutral is not null)
            return savedNeutral;
        string facePath = scratch();
        string bodyPath = scratch();
        try
        {
            progress.Report(new(4, "准备 Lumen 人物快照"));
            Copy(faceSource, facePath, token);
            Copy(bodySource, bodyPath, token);
            using var head = DnaDocument.Open(facePath);
            using var body = DnaDocument.OpenBody(bodyPath);
            head.Appearance = mouth;
            head.SurfaceAppearance = surface;
            head.MaterialMaps = maps;
            head.MaterialInstances = instances;
            head.WardrobeAppearance = wardrobe;
            head.NativeOutfitPreview = outfit;
            var character = new WholeCharacter(body, neutralBody, null, 0, 0);
            var neutral = savedNeutral ?? character.Evaluate(head, head.NeutralControls(), default).Preview;
            if (package is not null)
            {
                var packageProgress = new Progress<ImportProgress>(value => progress.Report(new(4 + value.Percent / 5, value.Stage)));
                UnrealCharacterPackage.Write(package, name, head, body, scratch, token, packageProgress,
                    MouthAppearance.Default, SurfaceAppearance.Default, nativeFacialGrooms, authoredLashAppearance: mouth);
            }
            return neutral;
        }
        finally
        {
            DnaDocument.DeleteScratch(facePath);
            DnaDocument.DeleteScratch(bodyPath);
        }
    }

    private static FileStream Pin(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan);

    private static void Copy(FileStream input, string path, CancellationToken token)
    {
        using var output = File.Create(path);
        FitProject.Copy(input, output, input.Length, token);
    }

    public void Dispose()
    {
        faceSource.Dispose();
        bodySource.Dispose();
    }
}
