using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal sealed partial class SurfaceEditPanel
{
    private Control MakeupPanel()
    {
        var looks = MakeupLook.BuiltIn;
        var presets = Cards("makeupLook", looks.Select(look => look.Name).ToArray(),
            i => LookSample(looks[i]), i =>
            {
                var next = looks[i].Apply(new(state, mouth));
                Raise(next.Surface, next.Mouth);
            }, refresh.Add, i =>
            {
                var current = new MaterialEditLook(state, mouth);
                return looks[i].Apply(current) == current;
            }, columns: looks.Length);

        return Stack(new MaterialSection("makeupLookSection", "整套妆容", presets, expanded: true), PersonalMakeupPanel(),
            MakeupSection("makeupFoundationSection", "粉底", "foundation", [],
                m => m.Foundation, (m, v) => m with { Foundation = v }, concealer: true),
            MakeupSection("makeupEyeSection", "眼妆", "eyeMakeup",
                ["无", "细眼线", "柔和烟熏", "全眼细线", "猫眼", "晕染", "浓烟熏", "双层", "经典粗线"],
                m => m.Eyes, (m, v) => m with { Eyes = v }, secondary: true, metal: true),
            MakeupLashSection(),
            MakeupSection("makeupBlushSection", "腮红", "blush", ["无", "斜扫", "苹果肌", "低扫", "高弧"],
                m => m.Blush, (m, v) => m with { Blush = v }),
            MakeupSection("makeupLipSection", "唇妆", "lipMakeup", ["无", "自然", "饱满", "唇峰"],
                m => m.Lips, (m, v) => m with { Lips = v }, metal: true));
    }

    private CheckBox LayerSwitch(string name, string title, Func<bool> read, Action<bool> write)
    {
        var button = BodyParameterStyle.Toggle("显示", name);
        button.AccessibleName = title + "图层可见性";
        button.CheckedChanged += (_, _) => { if (!refreshing) write(button.Checked); };
        refresh.Add(() =>
        {
            button.Checked = read();
            button.Text = button.Checked ? "已显示" : "已关闭";
        });
        return button;
    }

    private Control MakeupLashSection()
    {
        LashStyle Style() => !mouth.LashStyleOverride && authoredLashes != LashStyle.None ? authoredLashes : mouth.LashStyle;
        var toggle = LayerSwitch("makeupLashesEnabled", "睫毛", () => mouth.LashesEnabled && Style() != LashStyle.None,
            enabled => Raise(state, mouth with { LashesEnabled = enabled, LashStyleOverride = true,
                LashStyle = Style() == LashStyle.None ? LashStyle.ShortFine : Style() }));
        var cards = Cards("makeupLashStyle", ["短稀疏", "短细密", "短轻盈", "长微卷", "长卷翘", "长浓密"],
            i => MouthEditPanel.DrawLashSample(i + 1),
            i => Raise(state, mouth with { LashStyle = (LashStyle)(i + 1), LashStyleOverride = true, LashesEnabled = true }),
            refresh.Add, i => (int)Style() == i + 1, columns: 3);
        return new MaterialSection("makeupLashSection", "睫毛", Stack(cards,
            ColorField("染色", "makeupLashDye", () => mouth.LashDyeColor,
                value => Raise(state, mouth with { LashDyeColor = value }),
                () => Raise(state, mouth with { LashDyeColor = originalMouth.LashDyeColor })),
            Number("粗糙度", "makeupLashRoughness", () => mouth.LashRoughness,
                value => Raise(state, mouth with { LashRoughness = value }),
                reset: () => Raise(state, mouth with { LashRoughness = originalMouth.LashRoughness }))), headerAction: toggle);
    }

    private static Bitmap LookSample(MakeupLook look)
    {
        using var eye = StyleSample("eyeMakeup", look.Makeup.Eyes.Style);
        var image = new Bitmap(106, 52);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(StudioStyle.InputFill);
        var cropHeight = Math.Min(eye.Height, eye.Width * 52 / 78);
        graphics.DrawImage(eye, new Rectangle(0, 0, 78, 52),
            new Rectangle(0, (eye.Height - cropHeight) / 2, eye.Width, cropHeight), GraphicsUnit.Pixel);
        var colors = new[] { look.Makeup.Eyes.Color, look.Makeup.Blush.Color, look.Makeup.Lips.Color };
        for (int i = 0; i < colors.Length; i++)
        {
            using var brush = new SolidBrush(DisplayColor(colors[i]));
            graphics.FillRectangle(brush, 80, i * 18, 26, 16);
        }
        return image;
    }
}
