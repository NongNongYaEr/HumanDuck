using System.Numerics;
using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal enum SurfacePage { Skin, Eyes, Makeup }
internal enum SurfaceEye { Left, Both, Right }

internal sealed partial class SurfaceEditPanel : UserControl
{
    private readonly List<Action> refresh = [];
    private readonly Control[] pages;
    private readonly ComboBox expression = Selector(["中性", "闭眼", "张嘴", "微笑"], "materialExpression");
    private readonly CheckBox fullBody = BodyParameterStyle.Toggle("整人", "surfaceWholeBody");
    private readonly Button undo = StudioStyle.Button("撤销"), redo = StudioStyle.Button("重做");
    private readonly Button reset = StudioStyle.Button("重置本次"), cancel = StudioStyle.Button("取消");
    private readonly Button apply = StudioStyle.Button("应用材质", primary: true);
    private readonly Label notice = StudioStyle.Label("", StudioStyle.Muted);
    private readonly MaterialPalettePicker tonePicker = new(
        SampleLegacyTone, "肤色明度和冷暖", invertY: true)
    { Height = 150, Dock = DockStyle.Top, Name = "skinTonePicker" };
    private readonly BodyParameterScroller scroll;
    private SkinTonePopup? tonePopup;
    private SurfaceAppearance state = SurfaceAppearance.Default;
    private SurfaceAppearance original = SurfaceAppearance.Default;
    private SurfaceEye eyeSide = SurfaceEye.Both;
    private bool refreshing;
    private bool canShowBody;
    private bool hasCalibratedTone;
    internal SkinLibraryPanel SkinShelf { get; } = new();

    private MouthAppearance mouth = MouthAppearance.Default, originalMouth = MouthAppearance.Default;
    private LashStyle authoredLashes;
    internal event Action<MaterialEditLook>? Changed;
    internal event Action? GestureStarted;
    internal event Action<bool>? GestureFinished;
    internal event Action? ViewChanged, ExpressionChanged, ApplyRequested, CancelRequested, ResetRequested;
    internal event Action<bool>? HistoryRequested;
    internal SurfacePage Page { get; private set; }
    internal bool FullBody => fullBody.Checked && canShowBody;
    internal CharacterViewportFrame? DetailFrame { get; private set; }
    internal FitCheckPose Expression => (FitCheckPose)Math.Max(0, expression.SelectedIndex);
    private SkinAppearance Skin => state.Skin ?? SkinAppearance.Default;
    private EyeAppearance Eye => EyeAt(state);
    private MakeupAppearance Makeup => state.Makeup ?? MakeupAppearance.Default;

    internal SurfaceEditPanel()
    {
        Name = "surfaceEditPanel";
        Dock = DockStyle.Fill;
        BackColor = BodyParameterStyle.Panel;
        ForeColor = BodyParameterStyle.Text;
        reset.Name = "surfaceReset";
        pages = [SkinPanel(), EyesPanel(), MakeupPanel()];
        notice.MaximumSize = new Size(302, 0);
        notice.AutoSize = false;
        notice.AutoEllipsis = true;
        notice.Height = 19;
        var pageStack = new PaneWidthStack { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
        pageStack.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var page in pages)
            MaterialPanelControls.Add(pageStack, page);
        scroll = MaterialPanelControls.Scroll(pageStack);
        var preview = Row(StudioStyle.Label("预览", BodyParameterStyle.Muted), expression, fullBody);
        preview.Dock = DockStyle.Top;
        preview.Padding = new(8, 3, 3, 2);
        preview.BackColor = BodyParameterStyle.Group;
        var footer = Stack(Row(undo, redo, reset), notice, StudioStyle.CommitRow(apply, cancel));
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new(8, 4, 3, 4);
        footer.BackColor = BodyParameterStyle.Group;
        Controls.Add(scroll);
        Controls.Add(footer);
        Controls.Add(preview);
        expression.SelectedIndexChanged += (_, _) => { if (!refreshing) ExpressionChanged?.Invoke(); };
        fullBody.CheckedChanged += (_, _) =>
        {
            if (refreshing)
                return;
            DetailFrame = null;
            ViewChanged?.Invoke();
        };
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        reset.Click += (_, _) => ResetRequested?.Invoke();
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        cancel.Click += (_, _) => CancelRequested?.Invoke();
        SetPage(SurfacePage.Skin, false);
    }

    internal void SetTonePalette(bool calibrateTone)
    {
        if (hasCalibratedTone != calibrateTone)
        {
            hasCalibratedTone = calibrateTone;
            tonePicker.SetPalette(calibrateTone ? SampleCreatorTone : SampleLegacyTone);
            tonePopup?.ShowPaletteName(calibrateTone);
        }
    }

    internal void Begin(SurfacePage page, MaterialEditLook look, LashStyle authored, bool whole, bool calibrateTone)
    {
        CloseSkinTonePopup();
        SetTonePalette(calibrateTone);
        original = look.Surface;
        originalMouth = look.Mouth;
        resetPresetForm?.Invoke();
        SetCompareEnabled(false);
        authoredLashes = authored;
        canShowBody = whole;
        SkinShelf.SetTarget(whole);
        refreshing = true;
        DetailFrame = null;
        fullBody.Enabled = whole;
        fullBody.Checked = false;
        expression.SelectedIndex = 0;
        eyeSide = SurfaceEye.Both;
        refreshing = false;
        bool reloadMakeup = Page == page && page == SurfacePage.Makeup;
        SetPage(page, false);
        if (reloadMakeup)
            loadPresetList?.Invoke();
        scroll.ScrollToStart();
        Display(look, false, false, false, false);
        SetStatus("离线预览 · 可切换表情检查材质分区。");
    }

    internal void SetPage(SurfacePage page, bool notify = true)
    {
        if (refreshing)
            return;
        bool changed = Page != page;
        if (changed && page != SurfacePage.Skin)
            CloseSkinTonePopup();
        Page = page;
        if (changed && page == SurfacePage.Makeup)
            loadPresetList?.Invoke();
        refreshing = true;
        if (page != SurfacePage.Skin && DetailFrame is not null)
        {
            DetailFrame = null;
            fullBody.Checked = false;
        }
        for (int i = 0; i < pages.Length; i++)
            pages[i].Visible = i == (int)page;
        refreshing = false;
        if (changed)
            scroll.ScrollToStart();
        if (changed && notify)
            ViewChanged?.Invoke();
    }

    internal void Display(MaterialEditLook current, bool canUndo, bool canRedo, bool dirty, bool ready)
    {
        state = current.Surface;
        mouth = current.Mouth;
        RefreshValues();
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
        reset.Enabled = dirty;
        apply.Enabled = dirty && ready;
    }

    internal void SetStatus(string text, bool error = false)
    {
        notice.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
        notice.Text = text;
    }

    private void RefreshValues()
    {
        refreshing = true;
        try
        {
            foreach (var update in refresh)
                update();
            tonePicker.SetTone(new(Skin.ToneU, Skin.ToneV));
        }
        finally { refreshing = false; }
    }

    private Control SkinPanel()
    {
        WireCompare(SkinShelf.Compare);
        var library = new MaterialSection("skinLibrarySection", "皮肤库", SkinShelf);
        library.ExpansionChanged += open => { if (open) _ = SkinShelf.ReloadAsync(); };
        var main = Stack(SkinToneField(),
            Choice("面部微纹理强度", "faceDetail", ["原始", "低", "中", "高"], () => Skin.FaceDetail,
                v => SetSkin(s => s with { FaceDetail = v })),
            CreatorBodyTextureField(),
            SkinNumber("粗糙度", "skinRoughness", s => s.Roughness, (s, v) => s with { Roughness = v }, .85f, 1.15f));
        var hands = Stack(Row(DetailView("查看手部", "skinHandsFrame", CharacterViewportFrame.Hands),
                DetailView("查看脚部", "skinFeetFrame", CharacterViewportFrame.Feet),
                DetailView("回到脸部", "skinFaceFrame", null)),
            SkinNumber("掌面明度", "palmLightness", s => s.PalmLightness, (s, v) => s with { PalmLightness = v }),
            SkinNumber("掌面色调", "palmTint", s => s.PalmTint, (s, v) => s with { PalmTint = v }),
            SkinNumber("掌纹暗部", "palmCavity", s => s.PalmCavityDarkness, (s, v) => s with { PalmCavityDarkness = v }),
            StudioStyle.Heading("指甲", 10), NailFields(false), StudioStyle.Heading("趾甲", 10), NailFields(true));
        var freckles = Stack(Cards("freckleStyle", ["无", "鼻梁", "面颊", "广布"],
                i => StyleSample("freckle", i), v => SetFreckles(f => f with { Style = v }),
                refresh.Add, i => Skin.Freckles.Style == i),
            FreckleNumber("密度", "freckleDensity", f => f.Density, (f, v) => f with { Density = v }),
            FreckleNumber("强度", "freckleStrength", f => f.Strength, (f, v) => f with { Strength = v }),
            FreckleNumber("饱和度", "freckleSaturation", f => f.Saturation, (f, v) => f with { Saturation = v }),
            FreckleNumber("色调偏移", "freckleTone", f => f.ToneShift, (f, v) => f with { ToneShift = v }));
        var region = new SkinAccentRegionPicker();
        Vector3 Current(SkinAccents value) => region.SelectedIndex switch
        {
            0 => value.Scalp, 1 => value.Forehead, 2 => value.Nose, 3 => value.UnderEye,
            4 => value.Cheeks, 5 => value.Lips, 6 => value.Chin, _ => value.Ears
        };
        void SetRegion(Vector3 value) => SetSkin(s => s with
        {
            Accents = region.SelectedIndex switch
            {
                0 => s.Accents with { Scalp = value }, 1 => s.Accents with { Forehead = value },
                2 => s.Accents with { Nose = value }, 3 => s.Accents with { UnderEye = value },
                4 => s.Accents with { Cheeks = value }, 5 => s.Accents with { Lips = value },
                6 => s.Accents with { Chin = value }, _ => s.Accents with { Ears = value }
            }
        });
        region.SelectedIndexChanged += (_, _) => { if (!refreshing) RefreshValues(); };
        Vector3 Values() => Current(Skin.Accents);
        Vector3 OriginalValues() => Current((original.Skin ?? SkinAppearance.Default).Accents);
        var accents = Stack(region,
            Number("红润度", "accentRedness", () => Values().X, v => SetRegion(Values() with { X = v }),
                reset: () => SetRegion(Values() with { X = OriginalValues().X })),
            Number("饱和度", "accentSaturation", () => Values().Y, v => SetRegion(Values() with { Y = v }),
                reset: () => SetRegion(Values() with { Y = OriginalValues().Y })),
            Number("明度", "accentLightness", () => Values().Z, v => SetRegion(Values() with { Z = v }),
                reset: () => SetRegion(Values() with { Z = OriginalValues().Z })));
        return Stack(library, new MaterialSection("skinBaseSection", "肤色与纹理", main, expanded: true),
            new MaterialSection("skinHandsSection", "手与脚", hands),
            new MaterialSection("skinFreckleSection", "雀斑", freckles),
            new MaterialSection("skinAccentSection", "局部肤色", accents));
    }

    private Control SkinToneField()
    {
        tonePicker.Changed += uv => SetTone(uv.X, uv.Y);
        tonePicker.GestureStarted += () => GestureStarted?.Invoke();
        tonePicker.GestureFinished += committed => GestureFinished?.Invoke(committed);
        var popup = tonePopup = new SkinTonePopup(tonePicker,
            Number("明度", "skinToneU", () => Skin.ToneU, v => SetTone(v, Skin.ToneV),
                reset: () => ResetTone(OriginalSkin().ToneU, Skin.ToneV)),
            Number("冷暖", "skinToneV", () => Skin.ToneV, v => SetTone(Skin.ToneU, v),
                reset: () => ResetTone(Skin.ToneU, OriginalSkin().ToneV)));
        var swatch = StudioStyle.Button("");
        swatch.Name = "skinToneSwatch";
        swatch.AccessibleName = "打开肤色取色器";
        swatch.Padding = Padding.Empty;
        swatch.Margin = new Padding(0, 1, 0, 1);
        refresh.Add(UpdateSwatch);
        swatch.EnabledChanged += (_, _) => UpdateSwatch();
        swatch.Click += (_, _) =>
        {
            if (FindForm() is { } owner)
                popup.Open(owner, swatch);
        };
        return Property("肤色", swatch, ResetField("肤色", "skinTone",
            () => ResetTone(OriginalSkin().ToneU, OriginalSkin().ToneV)));

        SkinAppearance OriginalSkin() => original.Skin ?? SkinAppearance.Default;

        void SetTone(float lightness, float warmth)
        {
            if (Skin.ToneU != lightness || Skin.ToneV != warmth)
                SetSkin(s => s with { ToneU = lightness, ToneV = warmth,
                    CalibratedTone = hasCalibratedTone });
        }

        void ResetTone(float lightness, float warmth)
        {
            var before = OriginalSkin();
            bool calibrated = lightness == before.ToneU && warmth == before.ToneV ?
                before.CalibratedTone : Skin.CalibratedTone;
            SetSkin(s => s with { ToneU = lightness, ToneV = warmth, CalibratedTone = calibrated });
        }

        void UpdateSwatch()
        {
            var skin = Skin;
            bool originalTone = !skin.CalibratedTone && skin.ToneU == .5f && skin.ToneV == .5f;
            if (originalTone)
            {
                swatch.BackColor = StudioStyle.Raised;
                swatch.ForeColor = StudioStyle.Text;
            }
            else
                Swatch(swatch, skin.CalibratedTone && hasCalibratedTone ? skin.PaletteTone : skin.ToneColor);
            swatch.Text = originalTone ? "原肤色" : "";
            swatch.AccessibleDescription = originalTone ? "保留人物当前贴图的肤色。" :
                "查看当前选择的肤色。人物视口会显示带光照的效果。";
        }
    }

    private static Vector3 SampleLegacyTone(Vector2 uv) => new SkinAppearance { ToneU = uv.X, ToneV = uv.Y }.ToneColor;

    private static Vector3 SampleCreatorTone(Vector2 uv) => CreatorSkinTonePalette.Sample(uv.X, uv.Y) ?? SampleLegacyTone(uv);

    internal void CloseSkinTonePopup() => tonePopup?.Dismiss();

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
            CloseSkinTonePopup();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CloseSkinTonePopup();
            tonePopup?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class SkinTonePopup : Form
    {
        private readonly MaterialPalettePicker picker;
        private readonly BodyParameterValue u, v;
        private readonly Label paletteName = StudioStyle.Label("", StudioStyle.Muted);

        internal SkinTonePopup(MaterialPalettePicker picker, Control uRow, Control vRow)
        {
            this.picker = picker;
            u = uRow.Controls.OfType<BodyParameterValue>().Single();
            v = vRow.Controls.OfType<BodyParameterValue>().Single();
            Name = "skinTonePopup";
            Text = "肤色";
            ClientSize = new(450, 250);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            StudioStyle.Dialog(this);
            ShowPaletteName(false);
            var controls = Stack(picker, uRow, vRow, paletteName);
            controls.Padding = new Padding(16);
            Controls.Add(controls);
        }

        internal void ShowPaletteName(bool creator) => paletteName.Text = creator ?
            "Creator 色板 · 在人物视口查看实际肤色" : "本地参考色板 · 在人物视口查看实际肤色";

        internal void Open(Form owner, Control anchor)
        {
            if (Visible)
            {
                Activate();
                return;
            }
            var anchorBounds = anchor.RectangleToScreen(anchor.ClientRectangle);
            var work = Screen.FromControl(anchor).WorkingArea;
            Location = work.IntersectsWith(owner.Bounds) ? PopupLocation(anchorBounds, Size, work) :
                new Point(anchorBounds.Left, anchorBounds.Bottom);
            Show(owner);
        }

        private static Point PopupLocation(Rectangle anchor, Size popup, Rectangle work)
        {
            int top = anchor.Bottom + popup.Height > work.Bottom ? anchor.Top - popup.Height : anchor.Bottom;
            return new(Math.Clamp(anchor.Left, work.Left, Math.Max(work.Left, work.Right - popup.Width)),
                Math.Clamp(top, work.Top, Math.Max(work.Top, work.Bottom - popup.Height)));
        }

        internal void Dismiss()
        {
            if (!Visible)
                return;
            picker.Capture = false;
            u.CancelDrag();
            v.CancelDrag();
            Hide();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Dismiss();
            }
            base.OnFormClosing(e);
        }
    }

    private Button DetailView(string label, string name, CharacterViewportFrame? frame)
    {
        var button = StudioStyle.Button(label);
        button.Name = name;
        refresh.Add(() => button.Enabled = frame is null || canShowBody);
        button.Click += (_, _) =>
        {
            DetailFrame = frame;
            refreshing = true;
            fullBody.Checked = frame is not null;
            refreshing = false;
            ViewChanged?.Invoke();
        };
        return button;
    }

    private Control EyesPanel()
    {
        var stock = EyePresets.Stock;
        var presets = Cards("eyePreset", Enumerable.Range(1, stock.Count).Select(i => $"预设 {i:000}").ToArray(),
            i => Iris(stock[i].Pattern, stock[i].Primary, stock[i].Secondary),
            i => Raise(state with { LeftEye = stock[i], RightEye = stock[i] }),
            refresh.Add, i => state.LeftEye == stock[i] && state.RightEye == stock[i],
            doubleClick: true);
        var patterns = Cards("irisPattern", Enumerable.Range(1, 9).Select(i => $"虹膜 {i:00}").ToArray(),
            i => Iris(i, new(.14f), new(.35f)), v => SetEye(e => e with { Pattern = v }),
            refresh.Add, i => EyeMatches(e => e.Pattern == i));
        var iris = Stack(patterns,
            EyeNumber("纹样旋转 °", "irisRotation", e => e.Rotation, (e, v) => e with { Rotation = v }, -180, 180, 5),
            EyePaletteColor("主色", "irisPrimary", primary: true),
            EyePaletteColor("次色", "irisSecondary", primary: false),
            Choice("混合方式", "irisBlendMethod", ["径向", "纹理"], () => Eye.Structural ? 1 : 0,
                v => SetEye(e => e with { Structural = v == 1 })),
            EyeNumber("混合比例", "irisBlend", e => e.Blend, (e, v) => e with { Blend = v }),
            EyeNumber("混合柔度", "irisBlendSoftness", e => e.BlendSoftness, (e, v) => e with { BlendSoftness = v }),
            EyeNumber("阴影细节", "irisShadow", e => e.Shadow, (e, v) => e with { Shadow = v }),
            EyeNumber("缘环尺寸", "irisRingSize", e => e.RingSize, (e, v) => e with { RingSize = v }),
            EyeNumber("缘环柔度", "irisRingSoftness", e => e.RingSoftness, (e, v) => e with { RingSoftness = v }),
            EyeColor("缘环颜色", "irisRingColor", e => e.RingColor, (e, v) => e with { RingColor = v }),
            EyeNumber("整体饱和度", "irisSaturation", e => e.Saturation, (e, v) => e with { Saturation = v }, 0, 2),
            EyeColor("整体染色", "irisTint", e => e.Tint, (e, v) => e with { Tint = v }));
        var pupil = Stack(PupilDilation(),
            EyeNumber("边缘羽化", "pupilFeather", e => e.Feather, (e, v) => e with { Feather = v }));
        var cornea = Stack(EyeNumber("角膜范围", "corneaSize", e => e.CorneaSize, (e, v) => e with { CorneaSize = v }, .145f, .185f, .005f),
            EyeNumber("角膜缘柔度", "limbusSoftness", e => e.LimbusSoftness, (e, v) => e with { LimbusSoftness = v }, .03f, .15f, .01f),
            EyeColor("角膜缘颜色", "limbusColor", e => e.LimbusColor, (e, v) => e with { LimbusColor = v }));
        var sclera = Stack(EyeNumber("血丝旋转", "scleraRotation", e => e.ScleraRotation, (e, v) => e with { ScleraRotation = v }),
            Choice("眼白色调", "scleraTintMode", ["随肤色", "自定义"], () => Eye.CustomScleraTint ? 1 : 0,
                v => SetEye(e => e with { CustomScleraTint = v == 1 })),
            EyeColor("自定义颜色", "scleraTint", e => e.ScleraTint, (e, v) => e with { ScleraTint = v, CustomScleraTint = true }),
            EyeNumber("透射范围", "transmissionSpread", e => e.TransmissionSpread, (e, v) => e with { TransmissionSpread = v }, .03f, .2f, .005f),
            EyeColor("透射颜色", "transmissionColor", e => e.TransmissionColor, (e, v) => e with { TransmissionColor = v }),
            EyeNumber("血丝强度", "vascularity", e => e.Vascularity, (e, v) => e with { Vascularity = v }, 0, 2),
            EyeNumber("血丝覆盖", "vascularityCoverage", e => e.VascularityCoverage, (e, v) => e with { VascularityCoverage = v }, .1f, .4f));
        var eyes = new[] { (SurfaceEye.Both, "双眼"), (SurfaceEye.Left, "左眼"), (SurfaceEye.Right, "右眼") };
        var scope = Segments(eyes.Select(item => (item.Item2, "eyeScope" + item.Item1,
            (Action)(() => { eyeSide = item.Item1; RefreshValues(); }))).ToArray());
        foreach (var (side, _) in eyes)
        {
            var button = (RadioButton)scope.Controls["eyeScope" + side]!;
            refresh.Add(() => button.Checked = eyeSide == side);
        }
        return Stack(new MaterialSection("eyeScopeSection", "编辑眼睛", Stack(scope), expanded: true),
            new MaterialSection("eyePresetSection", "双眼预设 · 双击应用", Stack(presets), expanded: true),
            new MaterialSection("eyeIrisSection", "虹膜", iris),
            new MaterialSection("eyePupilSection", "瞳孔", pupil),
            new MaterialSection("eyeCorneaSection", "角膜", cornea),
            new MaterialSection("eyeScleraSection", "巩膜", sclera));
    }

    private Control NailFields(bool toes)
    {
        string key = toes ? "toeNail" : "fingerNail";
        NailAppearance Get() => toes ? Skin.Toenails : Skin.Fingernails;
        void Set(Func<NailAppearance, NailAppearance> edit) => SetSkin(s => toes ?
            s with { Toenails = edit(s.Toenails) } : s with { Fingernails = edit(s.Fingernails) });
        return Stack(ColorField("颜色", key + "Color", () => Get().Color, v => Set(n => n with { Color = v })),
            Number("染色强度", key + "Amount", () => Get().Amount, v => Set(n => n with { Amount = v })),
            Number("粗糙度", key + "Roughness", () => Get().Roughness, v => Set(n => n with { Roughness = v })),
            Number("金属度", key + "Metallic", () => Get().Metallic, v => Set(n => n with { Metallic = v })));
    }

    private Control MakeupSection(string name, string title, string key, string[] styles, Func<MakeupAppearance, MakeupLayer> get,
        Func<MakeupAppearance, MakeupLayer, MakeupAppearance> put, bool secondary = false, bool metal = false, bool concealer = false)
    {
        MakeupLayer Get() => get(Makeup);
        MakeupLayer Initial() => get(original.Makeup ?? MakeupAppearance.Default);
        void Set(Func<MakeupLayer, MakeupLayer> edit) => Raise(state with { Makeup = put(Makeup, edit(Get())) });
        var toggle = LayerSwitch(key + "Enabled", title, () => Get() is { Hidden: false, Style: > 0 },
            enabled => Set(l => l with { Style = enabled ? Math.Max(1, l.Style) : l.Style, Hidden = !enabled }));
        var items = new List<Control>();
        if (!concealer)
            items.Add(Cards(key + "Style", styles, i => StyleSample(key, i), v => Set(l => l with { Style = v, Hidden = false }),
                refresh.Add, i => Get().Style == i));
        items.Add(ColorField("主色", key + "Color", () => Get().Color, v => Set(l => l with { Color = v }),
            () => Set(l => l with { Color = Initial().Color })));
        if (secondary)
            items.Add(ColorField("次色", key + "Secondary", () => Get().Secondary, v => Set(l => l with { Secondary = v }),
                () => Set(l => l with { Secondary = Initial().Secondary })));
        items.Add(Number(key is "eyeMakeup" or "lipMakeup" ? "透明度" : "强度", key + "Amount",
            () => Get().Amount, v => Set(l => l with { Amount = v }), reset: () => Set(l => l with { Amount = Initial().Amount })));
        items.Add(Number("粗糙度", key + "Roughness", () => Get().Roughness, v => Set(l => l with { Roughness = v }),
            reset: () => Set(l => l with { Roughness = Initial().Roughness })));
        if (metal)
            items.Add(Number("金属度", key + "Metallic", () => Get().Metallic, v => Set(l => l with { Metallic = v }),
                reset: () => Set(l => l with { Metallic = Initial().Metallic })));
        if (concealer)
            items.Add(Number("遮瑕", key + "Concealer", () => Get().Concealer, v => Set(l => l with { Concealer = v }),
                reset: () => Set(l => l with { Concealer = Initial().Concealer })));
        return new MaterialSection(name, title, Stack(items.ToArray()), headerAction: toggle);
    }

    private void SetSkin(Func<SkinAppearance, SkinAppearance> update) => Raise(state with { Skin = update(Skin) });
    private void SetFreckles(Func<FreckleAppearance, FreckleAppearance> update) => SetSkin(s => s with { Freckles = update(s.Freckles) });

    private void SetEye(Func<EyeAppearance, EyeAppearance> update)
        => UpdateEyes((_, eye) => update(eye));

    private void UpdateEyes(Func<SurfaceEye, EyeAppearance, EyeAppearance> update)
    {
        var next = state;
        if (eyeSide is SurfaceEye.Left or SurfaceEye.Both)
            next = next with { LeftEye = update(SurfaceEye.Left, state.LeftEye ?? EyeAppearance.Default) };
        if (eyeSide is SurfaceEye.Right or SurfaceEye.Both)
            next = next with { RightEye = update(SurfaceEye.Right, state.RightEye ?? EyeAppearance.Default) };
        Raise(next);
    }

    private EyeAppearance EyeAt(SurfaceAppearance appearance) => EyeAt(appearance, eyeSide);
    private static EyeAppearance EyeAt(SurfaceAppearance appearance, SurfaceEye side) =>
        (side == SurfaceEye.Right ? appearance.RightEye : appearance.LeftEye) ?? EyeAppearance.Default;
    private bool EyeMatches(Func<EyeAppearance, bool> test) => eyeSide switch
    {
        SurfaceEye.Left => state.LeftEye is { } left && test(left),
        SurfaceEye.Right => state.RightEye is { } right && test(right),
        _ => state.LeftEye is { } left && state.RightEye is { } right && test(left) && test(right)
    };

    private void Raise(SurfaceAppearance next, MouthAppearance? nextMouth = null)
    {
        if (refreshing)
            return;
        if (original.Skin is null && next.Skin == SkinAppearance.Default)
            next = next with { Skin = null };
        if (original.Makeup is null && next.Makeup == MakeupAppearance.Default)
            next = next with { Makeup = null };
        Changed?.Invoke(new(next, nextMouth ?? mouth));
    }

    private Control SkinNumber(string label, string name, Func<SkinAppearance, float> get,
        Func<SkinAppearance, float, SkinAppearance> set, float min = 0, float max = 1) =>
        Number(label, name, () => get(Skin), v => SetSkin(s => set(s, v)), min, max,
            reset: () => SetSkin(s => set(s, get(original.Skin ?? SkinAppearance.Default))));

    private Control FreckleNumber(string label, string name, Func<FreckleAppearance, float> get,
        Func<FreckleAppearance, float, FreckleAppearance> set) =>
        Number(label, name, () => get(Skin.Freckles), v => SetFreckles(f => set(f, v)),
            reset: () => SetFreckles(f => set(f, get((original.Skin ?? SkinAppearance.Default).Freckles))));

    private Control EyeNumber(string label, string name, Func<EyeAppearance, float> get,
        Func<EyeAppearance, float, EyeAppearance> set, float min = 0, float max = 1, float step = .02f) =>
        Number(label, name, () => get(Eye), v => SetEye(e => set(e, v)), min, max, step,
            () => UpdateEyes((side, eye) => set(eye, get(EyeAt(original, side)))));

    private Control PupilDilation()
    {
        const decimal minimum = .85m, span = .35m;
        return Number("瞳孔扩张", "pupilDilation", () => (float)DisplayValue(Eye), SetDilation,
            reset: () => UpdateEyes((side, eye) => eye with { Dilation = EyeAt(original, side).Dilation }));

        static decimal DisplayValue(EyeAppearance eye) =>
            decimal.Round(Math.Clamp(((decimal)eye.Dilation - minimum) / span, 0, 1), 2);

        void SetDilation(float value)
        {
            decimal normalized = (decimal)value;
            // Preserve the material value when the displayed number has not changed.
            if (EyeMatches(eye => DisplayValue(eye) == normalized))
                return;
            float dilation = (float)(minimum + span * normalized);
            UpdateEyes((_, eye) => DisplayValue(eye) == normalized ? eye : eye with { Dilation = dilation });
        }
    }

    private Control EyeColor(string label, string name, Func<EyeAppearance, Vector3> get,
        Func<EyeAppearance, Vector3, EyeAppearance> set) => ColorField(label, name, () => get(Eye), v => SetEye(e => set(e, v)),
            () => UpdateEyes((side, eye) => set(eye, get(EyeAt(original, side)))));

    private Control EyePaletteColor(string label, string name, bool primary)
    {
        Vector3 Get(EyeAppearance eye) => primary ? eye.Primary : eye.Secondary;
        Vector2? GetUv(EyeAppearance eye) => primary ? eye.PrimaryPaletteUv : eye.SecondaryPaletteUv;
        EyeAppearance Set(EyeAppearance eye, Vector3 rgb, Vector2? uv) => primary
            ? eye with { Primary = rgb, PrimaryPaletteUv = uv }
            : eye with { Secondary = rgb, SecondaryPaletteUv = uv };
        var button = StudioStyle.Button("取色 ▾");
        button.Name = name;
        button.AccessibleName = label + "调色板";
        button.Padding = Padding.Empty;
        var palette = new MaterialPalettePicker(IrisPalette.Sample, label + "调色板") { Name = name + "Palette", Height = 84 };
        var custom = StudioStyle.Button("自定义颜色…");
        custom.Name = name + "Custom";
        custom.Click += (_, _) => ChooseColor(Get(Eye), rgb => SetEye(eye =>
            DisplayColor(Get(eye)).ToArgb() == DisplayColor(rgb).ToArgb() ? eye : Set(eye, rgb, null)));
        var options = Stack(palette, Row(custom));
        options.Visible = false;
        bool expanded = false;
        button.Click += (_, _) =>
        {
            expanded = !expanded;
            options.Visible = expanded;
            button.Text = expanded ? "取色 ▴" : "取色 ▾";
            button.AccessibleDescription = expanded ? "已展开" : "已收起";
        };
        palette.Changed += uv => SetEye(eye => GetUv(eye) == uv ? eye : Set(eye, IrisPalette.Sample(uv), uv));
        palette.GestureStarted += () => GestureStarted?.Invoke();
        palette.GestureFinished += committed => GestureFinished?.Invoke(committed);
        refresh.Add(() =>
        {
            Swatch(button, Get(Eye));
            var uv = GetUv(Eye);
            palette.SetTone(EyeMatches(eye => GetUv(eye) == uv) ? uv : null);
        });
        return Stack(Property(label, button, ResetField(label, name, () => UpdateEyes((side, eye) =>
        {
            var before = EyeAt(original, side);
            return Set(eye, Get(before), GetUv(before));
        }))), options);
    }

    private Control Number(string label, string name, Func<float> get, Action<float> set,
        float min = 0, float max = 1, float step = .02f, Action? reset = null)
    {
        var bar = new BodyParameterValue(name, label, (decimal)step, showMeasurement: false, dragModifiers: true) { Height = 23 };
        var input = bar.Input!;
        input.Name = name;
        input.AccessibleName = label + "数值";
        input.DecimalPlaces = step >= 1 ? 0 : step < .02f ? 3 : 2;
        bar.SetRange((decimal)min, (decimal)max);
        refresh.Add(() => bar.Display((decimal)get(), null, false, true, "拖动调值，Ctrl 精调，Shift 加速，单击输入，方向键微调"));
        bar.Committed += Set;
        bar.DragStarted += () => GestureStarted?.Invoke();
        bar.Dragged += Set;
        bar.DragFinished += (committed, _) => GestureFinished?.Invoke(committed);
        return Property(label, bar, ResetField(label, name, reset));

        void Set(decimal amount)
        {
            if (!refreshing)
                set((float)amount);
        }
    }

    private Control Choice(string label, string name, string[] options, Func<int> get, Action<int> set)
    {
        var box = Selector(options, name);
        refresh.Add(() => box.SelectedIndex = Math.Clamp(get(), 0, options.Length - 1));
        box.SelectedIndexChanged += (_, _) => { if (!refreshing && box.SelectedIndex >= 0) set(box.SelectedIndex); };
        return Property(label, box);
    }

    private Control CreatorBodyTextureField()
    {
        var box = Selector(["人物原始纹理", "0", "1", "2", "3", "4", "5", "6", "7", "8"], "creatorBodyTextureIndex");
        var note = StudioStyle.Label("正在使用 Creator 的身体与胸口法线及凹隙图。", BodyParameterStyle.Muted);
        refresh.Add(() =>
        {
            box.SelectedIndex = Skin.CreatorBodyTextureIndex is int index ? index + 1 : 0;
            box.Enabled = canShowBody;
            note.Visible = Skin.CreatorBodyTextureIndex.HasValue;
        });
        box.SelectedIndexChanged += (_, _) =>
        {
            if (!refreshing && box.SelectedIndex >= 0)
                SetSkin(s => s with { CreatorBodyTextureIndex = box.SelectedIndex == 0 ? null : box.SelectedIndex - 1 });
        };
        return Stack(Property("身体纹理细节", box), note);
    }

    private Control ColorField(string label, string name, Func<Vector3> get, Action<Vector3> set, Action? reset = null)
    {
        var button = StudioStyle.Button("选择");
        button.Name = name;
        button.AccessibleName = label;
        button.Padding = new Padding(0, 1, 0, 1);
        button.Margin = new Padding(0, 1, 0, 1);
        refresh.Add(() => Swatch(button, get()));
        button.EnabledChanged += (_, _) => Swatch(button, get());
        button.Click += (_, _) => ChooseColor(get(), set);
        return Property(label, button, ResetField(label, name, reset));
    }

    private void ChooseColor(Vector3 before, Action<Vector3> set)
    {
        using var dialog = new ColorDialog { Color = DisplayColor(before), FullOpen = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            set(new(Decode(dialog.Color.R), Decode(dialog.Color.G), Decode(dialog.Color.B)));
    }

    private static Button? ResetField(string label, string name, Action? reset)
    {
        if (reset is null)
            return null;
        var button = StudioStyle.Button("↶");
        button.Name = name + "Reset";
        button.AccessibleName = "重置" + label;
        button.AccessibleDescription = "恢复进入本次材质编辑时的值";
        button.Padding = Padding.Empty;
        button.Margin = new Padding(2, 0, 0, 0);
        button.Click += (_, _) => reset();
        return button;
    }

    internal static ComboBox Selector(string[] labels, string name)
    {
        var box = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList, Width = 134 };
        box.Items.AddRange(labels);
        box.SelectedIndex = 0;
        StudioStyle.Input(box);
        return box;
    }

    private static FlowLayoutPanel Row(params Control[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        row.Controls.AddRange(items);
        return row;
    }

    private static void Swatch(Button button, Vector3 value)
    {
        button.BackColor = DisplayColor(value);
        button.ForeColor = button.BackColor.GetBrightness() > .55f ? StudioStyle.Surface : StudioStyle.Text;
    }

    internal static Color DisplayColor(Vector3 value) => Color.FromArgb(Encode(value.X), Encode(value.Y), Encode(value.Z));
    private static int Encode(float value) => Math.Clamp((int)MathF.Round(255 * (value <= .0031308f ? value * 12.92f :
        1.055f * MathF.Pow(value, 1 / 2.4f) - .055f)), 0, 255);
    internal static float Decode(byte value)
    {
        float encoded = value / 255f;
        return encoded <= .04045f ? encoded / 12.92f : MathF.Pow((encoded + .055f) / 1.055f, 2.4f);
    }
}
