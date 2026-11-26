using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HumanDuck;

internal static class FaceExpressionPreview
{
    internal const int FirstDeltaSlot = 6;
    internal const int FirstMaskSlot = 12;
    internal const int MaskCount = 10;
    internal const int WeightCount = 44;
    private const int MaskSize = 2048;
    private static readonly string[] LayerNames =
    [
        "blink_L blink_R browsRaiseInner_L browsRaiseInner_R",
        "browsRaiseOuter_L browsRaiseOuter_R chinRaise_L chinRaise_R",
        "jawOpen purse_DL purse_DR purse_UL",
        "purse_UR squintInner_L squintInner_R -",
        "browsDown_L browsDown_R browsLateral_L browsLateral_R",
        "mouthStretch_L mouthStretch_R neckStretch_L neckStretch_R",
        "noseWrinkler_L noseWrinkler_R - -",
        "cheekRaiseInner_L cheekRaiseInner_R cheekRaiseOuter_L cheekRaiseOuter_R",
        "cheekRaiseUpper_L cheekRaiseUpper_R smile_L smile_R",
        "lips_DL lips_DR lips_UL lips_UR",
        "lips_DL lips_DR lips_UL lips_UR"
    ];
    private static readonly int[] Family = [1, 1, 1, 1, 2, 2, 2, 3, 3, 1, 3];
    private static readonly ConditionalWeakTable<string[], Binding> Bindings = new();
    private static readonly Lazy<MaskAssets> LocalMasks = new(LoadMasks);

    private sealed record Binding(int[] Indices, bool Complete);
    private sealed record MaskAssets(MaterialTexture[]? Images, string? Error);
    private sealed record MaskIndex(int Version, int Width, int Height, string[] Sha256);

    internal static float[]? Weights(AnimatedFaceMapFrame? frame)
    {
        if (frame is null || frame.Values.Length != frame.Names.Length)
            return null;
        var binding = Bindings.GetValue(frame.Names, Bind);
        if (!binding.Complete || LocalMasks.Value.Images is null)
            return null;
        var values = new float[WeightCount];
        for (int i = 0; i < values.Length; i++)
        {
            int index = binding.Indices[i];
            if (index >= 0)
                values[i] = Math.Clamp(frame.Values[index], 0, 1);
        }
        return values;
    }

    internal static MaterialTexture? Texture(int slot) => LocalMasks.Value.Images?[slot - FirstMaskSlot];

    internal static int MaskSlots(int deltas)
    {
        int masks = 0;
        if ((deltas & 0b001001) != 0)
            masks |= 0b1000001111;
        if ((deltas & 0b010010) != 0)
            masks |= 0b0001110000;
        if ((deltas & 0b100100) != 0)
            masks |= 0b1110000000;
        return masks << FirstMaskSlot;
    }

    internal static string? Diagnostic(AnimatedFaceMapFrame? frame) => frame is null ||
        !Bindings.GetValue(frame.Names, Bind).Complete
        ? "当前头部 DNA 缺少模板的表情遮罩通道。"
        : LocalMasks.Value.Error;

    private static Binding Bind(string[] names)
    {
        var lookup = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < names.Length; i++)
            lookup.TryAdd(names[i], i);
        int[] indices = new int[WeightCount];
        bool complete = true;
        for (int layer = 0; layer < LayerNames.Length; layer++)
        {
            int family = Family[layer];
            string[] channels = LayerNames[layer].Split(' ');
            for (int channel = 0; channel < channels.Length; channel++)
            {
                string feature = channels[channel];
                int index = -1;
                if (feature != "-")
                {
                    string mask = layer >= 9 ? "13" : family.ToString();
                    if (!lookup.TryGetValue($"head_wm{family}_normal.head_wm{mask}_{feature}", out index))
                    {
                        complete = false;
                        index = -1;
                    }
                }
                indices[layer * 4 + channel] = index;
            }
        }
        return new(indices, complete);
    }

    private static MaskAssets LoadMasks()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "FaceMasks");
        var manifest = new FileInfo(Path.Combine(folder, "index.json"));
        if (!manifest.Exists)
            return new(null, "缺少本机 UE 5.8 表情遮罩。可保存贴图并交接到 UE。");
        try
        {
            if (manifest.Length is < 16 or > 4096)
                throw new InvalidDataException("遮罩索引大小无效。");
            var index = JsonSerializer.Deserialize<MaskIndex>(File.ReadAllBytes(manifest.FullName),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
            if (index is not { Version: 1, Width: MaskSize, Height: MaskSize, Sha256.Length: MaskCount })
                throw new InvalidDataException("遮罩索引的版本、尺寸或层数无效。");
            var progress = new Progress<ImportProgress>();
            var images = new MaterialTexture[MaskCount];
            for (int i = 0; i < images.Length; i++)
            {
                string path = Path.Combine(folder, $"mask-{i:00}.png");
                var image = MaterialTexture.Load(path, default, progress);
                if (image is not { Format: MaterialTextureFormat.Png, Width: MaskSize, Height: MaskSize } ||
                    !image.Sha256.Equals(index.Sha256[i], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"遮罩层 {i + 1} 的尺寸或校验值不符。");
                images[i] = image;
            }
            return new(images, null);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return new(null, $"本机表情遮罩无法读取。{error.Message}");
        }
    }
}
