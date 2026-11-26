namespace HumanDuck;

[Flags]
internal enum ViewportWardrobeVisibility
{
    None = 0,
    Grooms = 1,
    Clothing = 2,
    All = Grooms | Clothing
}

internal static class ViewportWardrobe
{
    internal static Scene Filter(Scene scene, ViewportWardrobeVisibility visibility)
    {
        if (visibility == ViewportWardrobeVisibility.All || scene.WardrobeLayers.Length == 0 && scene.NativeOutfitLayer is null)
            return scene;
        var outfit = (visibility & ViewportWardrobeVisibility.Clothing) != 0 ? scene.NativeOutfitLayer : null;
        var filtered = scene.WardrobeLayers.Where(layer => layer.Piece.Slot switch
        {
            WardrobeSlot.Hair or WardrobeSlot.Eyebrows or WardrobeSlot.Beard or WardrobeSlot.PeachFuzz =>
                (visibility & ViewportWardrobeVisibility.Grooms) != 0,
            WardrobeSlot.Top or WardrobeSlot.Bottom => (visibility & ViewportWardrobeVisibility.Clothing) != 0,
            _ => true
        }).ToArray();
        return filtered.Length == scene.WardrobeLayers.Length && ReferenceEquals(outfit, scene.NativeOutfitLayer)
            ? scene : scene with { WardrobeLayers = filtered, NativeOutfitLayer = outfit };
    }
}

internal sealed partial class MainForm
{
    internal ViewportWardrobeVisibility PreviewWardrobeVisibility { get; private set; } = ViewportWardrobeVisibility.All;
    private ViewportWardrobeVisibility EffectiveWardrobeVisibility => SculptQuickClay ? ViewportWardrobeVisibility.None : PreviewWardrobeVisibility;

    internal void SetViewportWardrobeVisibility(ViewportWardrobeVisibility visibility)
    {
        if ((visibility & ~ViewportWardrobeVisibility.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(visibility));
        if (PreviewWardrobeVisibility == visibility)
            return;
        PreviewWardrobeVisibility = visibility;
        wardrobeEditPanel.SetClothingPreviewVisible((visibility & ViewportWardrobeVisibility.Clothing) != 0);
        RefreshEffectiveWardrobeVisibility();
    }

    private void RefreshEffectiveWardrobeVisibility()
    {
        var visibility = EffectiveWardrobeVisibility;
        if (worker is not null)
            worker.WardrobeVisibility = visibility;
        if (fusionReferenceA is not null)
            fusionReferenceA.WardrobeVisibility = visibility;
        if (fusionReferenceB is not null)
            fusionReferenceB.WardrobeVisibility = visibility;
    }
}
