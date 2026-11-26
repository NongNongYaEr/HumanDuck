using System.Drawing.Imaging;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private static readonly (string Name, string Label, bool Clay, bool Wire)[] SculptDisplayModes =
    [
        ("Clay", "白模 · 无线框", true, false), ("ClayWire", "白模 · 线框", true, true),
        ("BaseColor", "基础色 · 无线框", false, false), ("BaseColorWire", "基础色 · 线框", false, true)
    ];
    private readonly ToolStripDropDownButton sculptDisplayMenu = new("流畅雕刻")
    {
        Name = "sculptDisplayMenu", AccessibleName = "雕刻显示", ToolTipText = "雕刻显示 · Z · Shift+Z 切换线框",
        Available = false, Overflow = ToolStripItemOverflow.Never
    };
    private readonly ToolStripButton sculptResultButton = new("看成品")
    {
        Name = "sculptResultButton", Overflow = ToolStripItemOverflow.Never, Available = false, ToolTipText = "在当前机位查看人物的完整材质与毛发"
    };
    private bool sculptResultPreview, sculptHairVisible, sculptBrowsVisible;
    private bool sculptDisplayInitialized, sculptBaseColor, sculptWireVisible;

    private LiveSculptDisplay? CurrentLiveSculptDisplay => SculptQuickClay || SculptBaseColor
        ? new(SculptQuickClay ? "clay" : "base", SculptQuickClay ? sculptHairVisible : PreviewWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms),
              SculptQuickClay ? sculptBrowsVisible : PreviewWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms))
        : null;
    private float sculptWirePixels = 1f;
    private int sculptWireRgb = 0x57737D;
    private ViewportBackgroundPicker? sculptWirePicker;

    private bool SculptBaseColor => sculptSession is not null && !sculptResultPreview && !SculptQuickClay && sculptBaseColor;
    private bool SupportsSculptWire => RequireUnrealViewport && liveUnrealSession is null && embeddedLibrary?.SetSculptWireframe is not null;
    private bool SculptWireActive => sculptSession is not null && !sculptResultPreview && SupportsSculptWire && sculptWireVisible;

    private void WireSculptDisplay()
    {
        sculptResultButton.Click += (_, _) =>
        {
            sculptResultPreview = !sculptResultPreview;
            UpdateSculptDisplay();
        };
        sculptDisplayMenu.DropDownOpening += (_, _) =>
        {
            foreach (var item in sculptDisplayMenu.DropDownItems.Cast<ToolStripItem>().ToArray())
                item.Dispose();
            AddSculptDisplayModes(sculptDisplayMenu.DropDownItems);
            StyleMenu(sculptDisplayMenu);
        };
    }

    private void UpdateSculptDisplayMenu()
    {
        bool active = sculptSession is not null;
        sculptResultButton.Available = sculptDisplayMenu.Available = active;
        sculptResultButton.Enabled = active && !busy && !uploading && !SculptStrokeActive && !closing;
        sculptResultButton.Checked = active && sculptResultPreview;
        sculptResultButton.Text = sculptResultButton.Checked ? "回到雕刻" : "看成品";
        sculptDisplayMenu.Enabled = active && !busy && !uploading && !SculptStrokeActive && !closing;
        if (!active)
        {
            sculptWirePicker?.Close();
            return;
        }
        sculptDisplayMenu.Text = sculptResultPreview ? "成品外观" : SculptQuickClay && !SculptWireActive
            ? "流畅雕刻" : SculptDisplayModes.FirstOrDefault(ModeChecked).Label ?? "雕刻显示";
        sculptDisplayMenu.ToolTipText = SupportsSculptWire ? "雕刻显示 · Z · Shift+Z 切换线框" : "雕刻显示 · Z";
    }

    private bool ModeChecked((string Name, string Label, bool Clay, bool Wire) mode) =>
        (mode.Clay ? SculptQuickClay : SculptBaseColor) && mode.Wire == SculptWireActive;

    private void AddSculptDisplayModes(ToolStripItemCollection items)
    {
        foreach (var mode in SculptDisplayModes)
        {
            var item = new ToolStripMenuItem(mode.Label)
            {
                Name = "sculptDisplay" + mode.Name, Checked = ModeChecked(mode), Enabled = !mode.Wire || SupportsSculptWire
            };
            item.Click += (_, _) => SelectSculptDisplay(mode.Clay, mode.Wire);
            items.Add(item);
        }
        items.Add(new ToolStripSeparator());
        AddGroom("头发", sculptHairVisible, value => sculptHairVisible = value);
        AddGroom("眉睫", sculptBrowsVisible, value => sculptBrowsVisible = value);

        void AddGroom(string label, bool visible, Action<bool> set)
        {
            var item = new ToolStripMenuItem(label) { Name = label == "头发" ? "sculptHair" : "sculptBrows", Checked = visible, Enabled = SculptQuickClay };
            item.Click += (_, _) =>
            {
                set(!visible);
                UpdateSculptDisplay();
            };
            items.Add(item);
        }
        if (!SupportsSculptWire)
            return;
        items.Add(new ToolStripSeparator());
        var width = new ToolStripMenuItem($"线宽 {sculptWirePixels:0.##} px") { Name = "sculptWireWidth" };
        foreach (float pixels in new[] { .5f, .75f, 1f, 1.5f, 2f, 3f })
        {
            var item = new ToolStripMenuItem($"{pixels:0.##} px") { Name = $"sculptWireWidth{(int)(pixels * 100)}",
                Checked = sculptWirePixels == pixels };
            item.Click += (_, _) =>
            {
                sculptWirePixels = pixels;
                RefreshSculptWireDisplay();
            };
            width.DropDownItems.Add(item);
        }
        items.Add(width);
        var swatch = new Bitmap(16, 14, PixelFormat.Format32bppPArgb);
        using (var surface = Graphics.FromImage(swatch))
        {
            surface.Clear(ViewportBackgroundPicker.FromRgb(sculptWireRgb));
            surface.DrawRectangle(SystemPens.ControlDark, 0, 0, 15, 13);
        }
        var color = new ToolStripMenuItem($"线框颜色…  #{sculptWireRgb:X6}", swatch)
        { Name = "sculptWireColor", ImageScaling = ToolStripItemImageScaling.None };
        color.Click += (_, _) => OpenSculptWirePicker();
        color.Disposed += (_, _) => swatch.Dispose();
        items.Add(color);
    }

    private void SelectSculptDisplay(bool clay, bool wire)
    {
        sculptResultPreview = false;
        sculptBaseColor = !clay;
        sculptWireVisible = wire;
        if (sculptPanel.QuickClay != clay)
            sculptPanel.ToggleQuickClay();
        else
            UpdateSculptDisplay();
    }

    private void RefreshSculptWireDisplay()
    {
        UpdateSculptDisplayMenu();
        if (EmbeddedLumenVisible)
            TickEmbeddedWorkspace();
    }

    private void OpenSculptWirePicker()
    {
        if (sculptWirePicker is { } active)
        {
            active.Activate();
            return;
        }
        int previous = sculptWireRgb;
        var picker = new ViewportBackgroundPicker(previous, "sculptWireColor", "线框颜色");
        sculptWirePicker = picker;
        picker.ColorChanged += Change;
        picker.FormClosed += (_, _) =>
        {
            sculptWirePicker = null;
            if (!picker.Accepted && !closing)
                Change(previous);
        };
        sculptDisplayMenu.HideDropDown();
        picker.Location = PointToScreen(new Point(Math.Max(0, ClientSize.Width - picker.Width - 16), 76));
        picker.Show(this);

        void Change(int rgb)
        {
            sculptWireRgb = rgb;
            RefreshSculptWireDisplay();
        }
    }
}
