using System.Text.Json;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private int? embeddedEyelashVariant;
    private MouthAppearance? embeddedEyelashPaint;
    private bool embeddedRenderedLashSelection;

    private bool HasEmbeddedLashSelection(MouthAppearance? appearance) =>
        appearance is { HasExplicitLashes: true } &&
        embeddedWorkspace?.EyelashGroomVariants.Contains((int)appearance.LashStyle) == true;

    private void SyncEmbeddedEyelashes(EmbeddedLibrary engine, MouthAppearance appearance, bool authoredLashes)
    {
        if ((!authoredLashes && !HasEmbeddedLashSelection(appearance) && embeddedEyelashVariant is null) ||
            engine.GetEyelashGroomVariant?.Invoke() == -2 ||
            engine.SetEyelashGroomVariant is not { } select || engine.SetEyelashGroomStyle is not { } paint)
            return;
        int variant = appearance.LashStyleOverride
            ? appearance.LashesEnabled ? (int)appearance.LashStyle : 0
            : -1;
        if (variant > 0 && embeddedWorkspace?.EyelashGroomVariants.Contains(variant) != true)
            return;
        if (embeddedEyelashVariant != variant)
        {
            EmbeddedLibrary.Check(select(variant), "HumanDuckEmbedded_SetEyelashGroomVariant");
            embeddedEyelashVariant = variant;
            embeddedEyelashPaint = null;
        }

        var style = MouthAppearance.Default;
        bool custom = appearance.LashDyeColor != style.LashDyeColor || appearance.LashMelanin != style.LashMelanin ||
            appearance.LashRedness != style.LashRedness || appearance.LashRoughness != style.LashRoughness;
        if (custom)
            style = style with { LashDyeColor = appearance.LashDyeColor, LashMelanin = appearance.LashMelanin,
                LashRedness = appearance.LashRedness, LashRoughness = appearance.LashRoughness };
        if (variant == 0 || embeddedEyelashPaint == style)
            return;
        string json = custom ? JsonSerializer.Serialize(new
        {
            basis = new { melanin = style.LashMelanin, redness = style.LashRedness, roughness = style.LashRoughness },
            dye = new { x = style.LashDyeColor.X, y = style.LashDyeColor.Y, z = style.LashDyeColor.Z }
        }) : "{}";
        EmbeddedLibrary.Check(paint(json, json.Length), "HumanDuckEmbedded_SetEyelashGroomStyle");
        embeddedEyelashPaint = style;
    }
}
