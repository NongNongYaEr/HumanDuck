using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed class CreatorLightingGallery : TableLayoutPanel
{
    private static readonly (ViewportLighting Preset, string Label, string Thumbnail, Color Tint)[] Presets =
    [
        (ViewportLighting.CreatorStudio, "棚拍", "Studio", Color.Silver),
        (ViewportLighting.CreatorSplit, "分侧光", "Split", Color.LightCyan),
        (ViewportLighting.CreatorFireside, "炉火", "Fireside", Color.BurlyWood),
        (ViewportLighting.CreatorMoonlight, "月光", "Moonlight", Color.LightSteelBlue),
        (ViewportLighting.CreatorTungsten, "钨丝灯", "Tungsten", Color.Goldenrod),
        (ViewportLighting.CreatorPortrait, "人像", "Portrait", Color.Gainsboro),
        (ViewportLighting.CreatorRedLantern, "红灯笼", "RedLantern", Color.Salmon),
        (ViewportLighting.CreatorTextureBooth, "纹理棚", "Studio", Color.WhiteSmoke)
    ];

    private readonly MaterialCard[] cards = new MaterialCard[Presets.Length];

    internal event Action<ViewportLighting, string>? SelectionRequested;

    internal static string PresetLabel(ViewportLighting preset) =>
        Presets[(int)preset - (int)ViewportLighting.CreatorStudio].Label;

    internal CreatorLightingGallery()
    {
        Name = "viewportCreatorLightingGallery";
        AccessibleName = "Creator 灯光环境";
        ColumnCount = 4;
        RowCount = 2;
        Padding = new Padding(3);
        Margin = Padding.Empty;
        BackColor = StudioStyle.Raised;
        for (int column = 0; column < ColumnCount; column++)
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        for (int row = 0; row < RowCount; row++)
            RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (int index = 0; index < Presets.Length; index++)
        {
            var (preset, label, file, tint) = Presets[index];
            var card = new MaterialCard(label, LoadThumbnail(file, tint),
                () => SelectionRequested?.Invoke(preset, label), doubleClick: false)
            {
                Name = $"viewportLighting{preset}", Dock = DockStyle.Fill, Margin = new Padding(2), TabIndex = index
            };
            cards[index] = card;
            Controls.Add(card, index % ColumnCount, index / ColumnCount);
        }
    }

    internal void SetSelection(ViewportLighting preset)
    {
        for (int index = 0; index < Presets.Length; index++)
            cards[index].Applied = Presets[index].Preset == preset;
    }

    private static Bitmap LoadThumbnail(string name, Color tint)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorLighting", name + ".png");
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length is > 0 and <= 2 * 1024 * 1024)
            {
                using var image = Image.FromFile(path);
                if (image.Width is > 0 and <= 512 && image.Height is > 0 and <= 512)
                    return new Bitmap(image);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException) { }

        var preview = new Bitmap(64, 58);
        using var graphics = Graphics.FromImage(preview);
        graphics.Clear(StudioStyle.Canvas);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var sphere = new GraphicsPath();
        sphere.AddEllipse(11, 8, 42, 42);
        using var light = new PathGradientBrush(sphere)
        {
            CenterPoint = new PointF(26, 22), CenterColor = tint, SurroundColors = [BodyParameterStyle.Track]
        };
        graphics.FillPath(light, sphere);
        return preview;
    }
}
