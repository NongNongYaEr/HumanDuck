using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal sealed record UnrealOutfitSizeList(string[] Names, int Skipped, string[]? NormalizeSizes, UnrealOutfitPalette? Palette = null);

internal static class UnrealOutfitSizes
{
    private const string ReportFile = "OutfitSizes.json";

    internal static Task<UnrealOutfitSizeList> ReadAsync(UnrealTarget target, string asset, CancellationToken token)
        => ReadAsync(target, asset, null, token);

    internal static Task<UnrealOutfitSizeList> ReadAsync(UnrealTarget target, string asset, string? wardrobeItem, CancellationToken token)
    {
        if (!target.IsAvailable || !UnrealAssetReference.IsValid(asset) ||
            wardrobeItem is not null && !UnrealAssetReference.IsValid(wardrobeItem))
            throw new InvalidDataException("请先设置本机 UE 项目并填写有效的 Outfit 资产引用。");
        object request = wardrobeItem is null ? new { project = target.Project, asset } :
            new { project = target.Project, asset, wardrobe_item = wardrobeItem };
        return UnrealPreviewBridge.RunAsync(target.Editor, "OutfitSizes", "HumanDuckOutfitSizes", ReportFile, "Outfit 来源尺码",
            request, (path, cancel) => ReadReportAsync(path, asset, wardrobeItem, cancel), token);
    }

    private static async Task<UnrealOutfitSizeList> ReadReportAsync(string path, string asset, string? wardrobeItem, CancellationToken token)
    {
        if (new FileInfo(path).Length > 512 * 1024)
            throw new InvalidDataException("UE 返回的 Outfit 尺码报告过大。");
        await using var file = File.OpenRead(path);
        using var report = await JsonDocument.ParseAsync(file, new() { MaxDepth = 8 }, token).ConfigureAwait(false);
        var result = report.RootElement;
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out int number) || number != 1 ||
            !result.TryGetProperty("success", out var success) || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("UE 返回的 Outfit 尺码报告格式不匹配。");
        if (!success.GetBoolean())
        {
            string? error = result.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            throw new InvalidDataException(error switch
            {
                "asset_unavailable" => "所选项目或本机 UE 中找不到这个 Chaos Outfit。请检查对象引用及其依赖。",
                "not_resizable" => "这个 Outfit 未提供可用于重拟合的来源尺码。",
                "too_many_sizes" => "Outfit 提供的来源尺码超出可读取的数量。",
                "palette_item_unmatched" => "找不到匹配的 UE 衣橱资产，或它的原始资产并非当前 Outfit。",
                "palette_unsupported" => "当前衣橱资产没有可编辑的单槽公开颜色。",
                "invalid_project" or "invalid_content" => "找不到目标 UE 项目或其 Content 文件夹。",
                _ => "本机 UE 无法读取这个 Outfit 的来源尺码。"
            });
        }
        if (!result.TryGetProperty("asset", out var echoed) || echoed.ValueKind != JsonValueKind.String ||
            !asset.Equals(echoed.GetString(), StringComparison.OrdinalIgnoreCase) ||
            !result.TryGetProperty("sizes", out var sizes) || sizes.ValueKind != JsonValueKind.Array || sizes.GetArrayLength() is 0 or > 512 ||
            !result.TryGetProperty("skipped", out var skipped) || skipped.ValueKind != JsonValueKind.Number ||
            !skipped.TryGetInt32(out int skippedCount) ||
            skippedCount < 0 || skippedCount > 512 - sizes.GetArrayLength())
            throw new InvalidDataException("UE 返回了与当前 Outfit 不匹配的尺码报告。");
        var names = new List<string>();
        foreach (var row in sizes.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("UE 返回的 Outfit 尺码条目无效。");
            if (row.GetString() is { } name && UnrealOutfitAsset.IsValidSourceSize(name) &&
                !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                names.Add(name);
            else
                skippedCount++;
        }
        if (names.Count == 0)
            throw new InvalidDataException("这个 Outfit 的来源尺码无法写入 Human鸭 角色包。");
        string[]? normalizeSizes = null;
        if (result.TryGetProperty("normalize_skin_weights_sizes", out var supported))
        {
            if (supported.ValueKind != JsonValueKind.Array || supported.GetArrayLength() > sizes.GetArrayLength())
                throw new InvalidDataException("UE 返回的蒙皮权重归一化尺码无效。");
            var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in supported.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("UE 返回的蒙皮权重归一化尺码无效。");
                if (row.GetString() is { } name && names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    available.Add(name);
            }
            normalizeSizes = available.ToArray();
        }
        return new(names.ToArray(), skippedCount, normalizeSizes,
            wardrobeItem is null ? null : ReadPalette(result, wardrobeItem));
    }

    private static UnrealOutfitPalette ReadPalette(JsonElement result, string wardrobeItem)
    {
        const string error = "UE 返回的套装公开颜色与当前衣橱资产不匹配。";
        if (!result.TryGetProperty("wardrobe_item", out var item) || item.ValueKind != JsonValueKind.String ||
            !wardrobeItem.Equals(item.GetString(), StringComparison.OrdinalIgnoreCase) ||
            !result.TryGetProperty("colors", out var colors) || colors.ValueKind != JsonValueKind.Array ||
            colors.GetArrayLength() is 0 or > UnrealOutfitPalette.ColorLimit)
            throw new InvalidDataException(error);
        var rows = new List<UnrealOutfitColor>();
        foreach (var row in colors.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("default", out var color) || color.ValueKind != JsonValueKind.Array || color.GetArrayLength() != 4)
                throw new InvalidDataException(error);
            float[] values = color.EnumerateArray().Select(channel =>
                channel.ValueKind == JsonValueKind.Number && channel.TryGetSingle(out float value) ? value : float.NaN).ToArray();
            rows.Add(new(ReadName("id"), ReadName("slot"), ReadName("parameter"), ReadName("label"),
                new Vector4(values[0], values[1], values[2], values[3])));

            string ReadName(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
        }
        var palette = new UnrealOutfitPalette(wardrobeItem, rows.ToArray());
        return palette.IsValid ? palette : throw new InvalidDataException(error);
    }
}
