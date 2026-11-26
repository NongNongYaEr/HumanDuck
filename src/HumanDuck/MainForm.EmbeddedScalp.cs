namespace HumanDuck;

internal sealed partial class MainForm
{
    private WardrobeAppearance? embeddedScalpBaseline;
    private EmbeddedScalpCharacter? embeddedScalpAnchor;
    private int? embeddedScalpVariant;
    private bool embeddedWardrobeDetached;
    private bool embeddedLibraryTransfer;

    private sealed record EmbeddedScalpCharacter(string Face, string Body, MouthAppearance Mouth,
        SurfaceAppearance? Surface, string Maps);

    private static EmbeddedScalpCharacter ReadEmbeddedScalpAnchor(OpenedLibraryCharacter opened, CancellationToken token)
    {
        var maps = opened.Head.MaterialMaps ?? MaterialOverrides.Empty;
        string textures = string.Join("|", MaterialOverrides.Slots.Select(slot =>
        {
            var image = maps.Get(slot.Region, slot.Kind);
            return image is null ? "-" : $"{image.Sha256}:{image.CavityEncoding}";
        }));
        return new(FitProject.HashFile(opened.Head.Source, token), FitProject.HashFile(opened.Character.Body.Source, token),
            opened.Head.Appearance, opened.Head.SurfaceAppearance, $"{maps.Enabled}:{maps.ExpressionEnabled}|{textures}");
    }

    private static readonly UnrealAuthoredGroom EmbeddedLongStraight = new(UnrealGroomAsset.LocalLongStraight,
        UnrealGroomAsset.LocalGroomSourceHead, 0, UnrealGroomAsset.LocalLongStraightBinding);

    private bool TryEmbeddedScalpWardrobe(WardrobeAppearance original, WardrobeAppearance current, out int variant)
    {
        variant = 0;
        if (embeddedWorkspace?.ScalpGroomVariants.TryGetValue("long-straight", out int longStraight) != true ||
            original.AuthoredGrooms?.Hair is not { } originalHair ||
            (current with { Hair = original.Hair, AuthoredGrooms = original.AuthoredGrooms }) != original ||
            current.AuthoredGrooms?.Items().Any(item => item.Slot != AuthoredGroomSlot.Hair &&
                original.AuthoredGrooms[item.Slot] != item.Link) == true)
            return false;

        var hair = current.AuthoredGrooms?.Hair;
        if (hair == originalHair && (current.Hair == original.Hair || EmbeddedScalpStyleOnly(original.Hair, current.Hair)))
            return true;
        if (hair is null && current.Hair is null)
        {
            variant = -1;
            return true;
        }
        if (hair == EmbeddedLongStraight && (UsesStagedLongStraight(current.Hair) ||
            EmbeddedScalpStyleOnly(WardrobeCatalog.For(WardrobeSlot.Hair).Single(item => item.Id == "long-straight").Choice, current.Hair)))
        {
            variant = longStraight;
            return true;
        }
        return false;
    }

    private bool TryEmbeddedScalpChoice(WardrobeEditor editor, WardrobeChoice? choice, out WardrobeAppearance appearance)
    {
        appearance = editor.State;
        if (!EmbeddedCharacterMatches || embeddedScalpBaseline is not { } staged ||
            embeddedLibrary?.SetScalpGroomVariant is null)
            return false;
        var authored = editor.State.AuthoredGrooms ?? AuthoredGroomWardrobe.Empty;
        var groom = choice is null ? null : choice.Style == "long-straight" ? EmbeddedLongStraight :
            EmbeddedScalpStyleOnly(staged.Hair, choice) ? staged.AuthoredGrooms?.Hair : null;
        if (choice is not null && groom is null)
            return false;
        var next = appearance with { Hair = choice, AuthoredGrooms = authored with { Hair = groom } };
        if (!TryEmbeddedScalpWardrobe(staged, EmbeddedScalpSelection(staged, next), out _))
            return false;
        appearance = next;
        return true;
    }

    private static bool UsesStagedLongStraight(WardrobeChoice? choice) =>
        choice == WardrobeCatalog.For(WardrobeSlot.Hair).Single(item => item.Id == "long-straight").Choice;

    private bool EmbeddedScalpStyleOnly(WardrobeChoice? staged, WardrobeChoice? edited) =>
        embeddedLibrary?.SetScalpGroomStyle is not null && staged is not null && edited is not null &&
        staged.Style == edited.Style && staged.Fit == edited.Fit && staged.Local == edited.Local && staged.Groom == edited.Groom;
}
