using System.Text.Json;

namespace HumanDuck;

internal static class UnrealOutfitPreview
{
    internal static async Task<NativeOutfitPreviewArchive> FitAsync(UnrealTarget target, DnaDocument head, DnaDocument body,
        UnrealOutfitAsset selection, CancellationToken token)
    {
        var key = NativeOutfitPreviewFitKey.For(selection) ??
            throw new InvalidDataException("套装预览需要关联原生套装并读取公开颜色。");
        if (!target.IsAvailable)
            throw new InvalidDataException("请先设置包含源套装的本机 UE 项目和编辑器。");
        var palette = selection.Palette!;
        var colors = palette.Colors.Select(row => new
        {
            id = row.Id, slot = row.Slot, parameter = row.Parameter,
            color = new[] { row.Default.X, row.Default.Y, row.Default.Z, row.Default.W }
        }).ToArray();
        var hashes = await Task.Run(() => (Head: FitProject.HashFile(head.Source, token), Body: FitProject.HashFile(body.Source, token)),
            token).ConfigureAwait(false);
        bool? resizeUvs = selection.Fitting?.ResizeUVs;
        var fitting = key.GeometryFitting with { ResizeUVs = resizeUvs };
        var request = new
        {
            project = target.Project, asset = key.Outfit, source_size = key.SourceSize,
            head_sha256 = hashes.Head, body_sha256 = hashes.Body,
            fitting = JsonSerializer.SerializeToElement(fitting, NativeOutfitPreviewArchive.FittingJson),
            palette = new { wardrobe_item = key.WardrobeItem, overrides = colors }
        };
        return await UnrealPreviewBridge.RunAsync(target.Editor, "OutfitPreview", "HumanDuckOutfitPreview", "OutfitPreview.json",
            "套装预览", request, (path, cancel) => Task.Run(() => NativeOutfitPreviewArchive.ReadGenerated(path, key,
                hashes.Head, hashes.Body, cancel, resizeUvs), cancel), token, new(head.Source, body.Source)).ConfigureAwait(false);
    }
}
