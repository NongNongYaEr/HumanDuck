namespace HumanDuck;

internal sealed partial class MainForm
{
    // FLinearColor::Gray (linear 0.5) displayed in the Creator's sRGB color swatch.
    private const int DefaultBackgroundSwatch = 0xbcbcbc;
    private readonly ToolStripDropDownButton viewportSpeed = new("速度 1×")
    {
        Name = "viewportNavigationSpeed", ToolTipText = "视口环绕、平移和缩放速度"
    };
    private readonly ToolStripMenuItem viewportDistanceSpeed = new("按距离调速")
    {
        Name = "viewportDistanceSpeed", CheckOnClick = true,
        ToolTipText = "按相机与取景点的距离调整平移和推拉，环绕仍使用选定倍率。"
    };
    private readonly ToolStripDropDownButton viewportEnvironment = new("棚拍")
    {
        Name = "viewportEnvironment", ToolTipText = "预览灯光 · L 加左键拖动调整方向"
    };
    private readonly NumericUpDown viewportLightAngle = new()
    {
        Name = "viewportLightAngle", AccessibleName = "灯光方向角度", Minimum = -270, Maximum = 270,
        DecimalPlaces = 1, Width = 65
    };
    private readonly CreatorLightingGallery creatorLighting = new();
    private readonly Button viewportBackgroundSwatch = new()
    {
        Name = "viewportBackgroundSwatch", AccessibleName = "背景颜色", Size = new Size(76, 24),
        FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false
    };
    private readonly Button viewportBackgroundReset = StudioStyle.Button("↶");
    private ViewportBackgroundPicker? viewportBackgroundPicker;
    private int? viewportBackgroundBeforePicker;
    private bool settingViewportLight;
    private readonly ToolStripDropDownButton viewportOverlays = new("叠加")
    {
        Name = "viewportOverlays", ToolTipText = "在视口显示人物状态、操控提示或坐标轴"
    };
    private readonly ToolStripMenuItem viewportStatusInfo = new("人物状态") { Name = "viewportOverlayStatus", CheckOnClick = true };
    private readonly ToolStripMenuItem viewportShortcutInfo = new("操控提示") { Name = "viewportOverlayShortcuts", CheckOnClick = true };
    private readonly ToolStripMenuItem viewportAxisInfo = new("坐标轴") { Name = "viewportOverlayAxis", CheckOnClick = true };
    private float viewportNavigationSpeed = 1;
    // UE scales translation by distance / 1000 cm. The local scene uses meters.
    private float ViewportTranslationSpeed => viewportNavigationSpeed *
        (viewportDistanceSpeed.Checked ? MathF.Min(camera.Distance / 10f, 1000f) : 1f);
    private ViewportLight viewportLighting;
    private (ViewportRenderStatus? Frame, ViewportAppearance Appearance, bool Fusion, ViewportPresentedRendering? Rendering) displayedStatus;
    private string? displayedStatusText;
    private ViewportLight ViewportLightForDocument => viewportBackgroundPicker is null ? viewportLighting :
        viewportLighting with { BackgroundRgb = viewportBackgroundBeforePicker };
    private bool lightModifier, rotatingLight;

    private void WireViewportToolbar()
    {
        foreach (var (speed, name) in new[] { (.5f, "Half"), (1f, "Normal"), (2f, "Double") })
        {
            var item = new ToolStripMenuItem($"{speed:0.0#}×")
            {
                Name = "viewportSpeed" + name, Tag = speed, Checked = speed == viewportNavigationSpeed
            };
            item.Click += (_, _) =>
            {
                if (!CanFrameViewport)
                    return;
                viewportNavigationSpeed = speed;
                foreach (var option in viewportSpeed.DropDownItems.OfType<ToolStripMenuItem>())
                    if (option.Tag is float)
                        option.Checked = option == item;
                UpdateSpeedLabel();
            };
            viewportSpeed.DropDownItems.Add(item);
        }
        viewportDistanceSpeed.CheckedChanged += (_, _) => UpdateSpeedLabel();
        viewportSpeed.DropDownItems.AddRange([new ToolStripSeparator(), viewportDistanceSpeed]);
        StyleMenu(viewportSpeed);
        creatorLighting.SelectionRequested += (preset, _) =>
        {
            SetViewportLight(viewportLighting with { Preset = preset });
            viewportEnvironment.HideDropDown();
        };
        viewportEnvironment.DropDownItems.AddRange([
            new ToolStripLabel("Creator 灯光环境") { ForeColor = StudioStyle.Text },
            new ToolStripControlHost(creatorLighting) { Name = "viewportCreatorLightingHost", AutoSize = false,
                Size = new Size(350, 150), Margin = Padding.Empty, Padding = Padding.Empty },
            new ToolStripSeparator()
        ]);
        foreach (var (light, label) in new[]
        {
            (ViewportLighting.Studio, "棚拍"), (ViewportLighting.Soft, "柔光"), (ViewportLighting.Rim, "轮廓光")
        })
        {
            var item = new ToolStripMenuItem(label) { Name = $"viewportLighting{light}", Tag = light,
                Checked = light == viewportLighting.Preset };
            item.Click += (_, _) => SetViewportLight(viewportLighting with { Preset = light });
            viewportEnvironment.DropDownItems.Add(item);
        }

        viewportBackgroundSwatch.Click += (_, _) => OpenViewportBackgroundPicker();
        viewportBackgroundReset.Name = "viewportBackgroundReset";
        viewportBackgroundReset.AccessibleName = "恢复默认背景颜色";
        viewportBackgroundReset.AutoSize = false;
        viewportBackgroundReset.Padding = Padding.Empty;
        viewportBackgroundReset.Size = new Size(30, 24);
        viewportBackgroundReset.Click += (_, _) =>
        {
            CloseViewportBackgroundPicker();
            SetViewportLight(viewportLighting with { BackgroundRgb = null });
        };
        var backgroundRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = StudioStyle.Raised,
            Padding = new Padding(7, 3, 5, 2) };
        var backgroundLabel = StudioStyle.Label("背景颜色", StudioStyle.Text);
        backgroundLabel.Margin = new Padding(0, 6, 8, 0);
        backgroundRow.Controls.AddRange([backgroundLabel, viewportBackgroundSwatch, viewportBackgroundReset]);

        StudioStyle.Input(viewportLightAngle);
        viewportLightAngle.ValueChanged += (_, _) =>
        {
            if (!settingViewportLight)
                SetViewportLight(viewportLighting with { YawDegrees = (float)viewportLightAngle.Value });
        };
        var angleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = StudioStyle.Raised,
            Padding = new Padding(7, 3, 4, 2) };
        var angleLabel = StudioStyle.Label("灯光方向（°）", StudioStyle.Text);
        angleLabel.Margin = new Padding(0, 6, 5, 0);
        angleRow.Controls.AddRange([angleLabel, viewportLightAngle]);
        var resetLight = new ToolStripMenuItem("恢复灯光方向") { Name = "viewportResetLightAngle" };
        resetLight.Click += (_, _) => viewportLightAngle.Value = 0;
        viewportEnvironment.DropDownItems.AddRange([new ToolStripSeparator(),
            new ToolStripControlHost(backgroundRow) { Name = "viewportBackgroundHost" },
            new ToolStripControlHost(angleRow) { Name = "viewportLightAngleHost" }, resetLight]);
        WireLumenPreviewMenu();
        StyleMenu(viewportEnvironment);
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.L && !e.Alt && !e.Control && !IsTextEditing() && HasViewportScene && markingAnchor is null)
                lightModifier = e.Handled = true;
        };
        KeyUp += (_, e) => { if (e.KeyCode == Keys.L) lightModifier = false; };
        Deactivate += (_, _) => lightModifier = false;
        viewportOverlays.DropDownItems.AddRange([viewportStatusInfo, viewportShortcutInfo, viewportAxisInfo]);
        foreach (ToolStripMenuItem item in viewportOverlays.DropDownItems)
            item.CheckedChanged += (_, _) => UpdateViewportOverlays();
        StyleMenu(viewportOverlays);
        WireViewportLod();
        WireViewportBones();
        focus.Name = "viewportFocus";
        // Right-aligned WinForms items are laid out from the right edge toward the left.
        var toolbar = new ToolStrip(sculptDisplayMenu, sculptResultButton, focus, viewportOverlays, viewportSkeleton, viewportViewModeMenu,
            viewportQualityMenu, viewportLod, viewportSpeed, viewportFraming, viewportEnvironment,
            viewportLumenAction, viewportLiveUnrealAction, viewportDisplay, sculptViewMenu)
        {
            Name = "viewportToolbar", AccessibleName = "视口工具栏", AutoSize = false, CanOverflow = true,
            GripStyle = ToolStripGripStyle.Hidden, BackColor = StudioStyle.Surface, Renderer = StudioStyle.Renderer,
            Padding = new Padding(8, 3, 8, 3), ShowItemToolTips = true
        };
        foreach (ToolStripItem item in toolbar.Items)
        {
            item.Alignment = ToolStripItemAlignment.Right;
            item.ForeColor = StudioStyle.Text;
            item.Padding = new Padding(6, 0, 6, 0);
            item.Margin = new Padding(2, 0, 2, 0);
        }
        toolbar.BackColor = StudioStyle.Canvas;
        StudioIcons.SetToolIcon(viewportFraming, StudioIcon.Frame, StudioStyle.Muted);
        StudioIcons.SetToolIcon(viewportEnvironment, StudioIcon.Lighting, StudioStyle.Muted);
        StudioIcons.SetToolIcon(viewportOverlays, StudioIcon.Layers, StudioStyle.Muted);
        StudioIcons.FitToolIcons(toolbar, 950);
        WireFaceTrackingViewport(toolbar);
        viewportLayout.MountToolbar(toolbar);
        RefreshViewportBackgroundControls();
    }

    private void UpdateSpeedLabel() => viewportSpeed.Text = viewportDistanceSpeed.Checked
        ? $"速度 {viewportNavigationSpeed:0.##}× · 距离"
        : $"速度 {viewportNavigationSpeed:0.##}×";

    private void SetViewportLight(ViewportLight light)
    {
        embeddedToolsDirty |= light.Bones != viewportLighting.Bones;
        if (light != viewportLighting)
        {
            CloseLumenPreview();
        }
        viewportLighting = light;
        if (liveUnrealSession is { } live)
            live.Lighting = light;
        settingViewportLight = true;
        viewportLightAngle.Value = (decimal)light.YawDegrees;
        settingViewportLight = false;
        creatorLighting.SetSelection(light.Preset);
        foreach (var option in viewportEnvironment.DropDownItems.OfType<ToolStripMenuItem>())
            if (option.Tag is ViewportLighting local)
            {
                option.Checked = local == light.Preset;
                if (option.Checked)
                    viewportEnvironment.Text = option.Text;
            }
        if (light.Preset >= ViewportLighting.CreatorStudio)
            viewportEnvironment.Text = "UE " + CreatorLightingGallery.PresetLabel(light.Preset);
        if (worker is not null)
            worker.Lighting = light;
        if (fusionReferenceA is not null)
            fusionReferenceA.Lighting = light;
        if (fusionReferenceB is not null)
            fusionReferenceB.Lighting = light;
        UpdateViewportOverlays();
        RefreshEmbeddedWorkspace();
    }

    private void RestoreViewportLook(ViewportLight light, ViewportDisplaySettings display = default)
    {
        CloseViewportBackgroundPicker();
        SetViewportLight(light);
        ApplyViewportDisplay(display);
    }

    private void CloseViewportBackgroundPicker()
    {
        var picker = viewportBackgroundPicker;
        viewportBackgroundPicker = null;
        picker?.Close();
    }

    private void OpenViewportBackgroundPicker()
    {
        if (!HasViewportScene)
            return;
        if (viewportBackgroundPicker is { } existing)
        {
            existing.Activate();
            return;
        }

        int? previous = viewportLighting.BackgroundRgb;
        var picker = new ViewportBackgroundPicker(previous ?? DefaultBackgroundSwatch);
        viewportBackgroundBeforePicker = previous;
        viewportBackgroundPicker = picker;
        picker.ColorChanged += rgb => SetViewportLight(viewportLighting with
            { BackgroundRgb = rgb == DefaultBackgroundSwatch ? null : rgb });
        picker.FormClosed += (_, _) =>
        {
            if (viewportBackgroundPicker != picker)
                return;
            viewportBackgroundPicker = null;
            if (!picker.Accepted && !closing)
                SetViewportLight(viewportLighting with { BackgroundRgb = previous });
        };
        viewportEnvironment.HideDropDown();
        picker.Location = PointToScreen(new Point(Math.Max(0, ClientSize.Width - picker.Width - 16), 76));
        picker.Show(this);
    }

    private void RefreshViewportBackgroundControls()
    {
        int rgb = viewportLighting.BackgroundRgb ?? DefaultBackgroundSwatch;
        viewportBackgroundSwatch.BackColor = ViewportBackgroundPicker.FromRgb(rgb);
        viewportBackgroundSwatch.ForeColor = ViewportBackgroundPicker.ContrastFor(viewportBackgroundSwatch.BackColor);
        viewportBackgroundSwatch.Text = $"#{rgb:X6}";
        viewportBackgroundSwatch.Enabled = HasViewportScene;
        viewportBackgroundReset.Enabled = HasViewportScene && viewportLighting.BackgroundRgb.HasValue;
    }

    private void RotateViewportLight(int delta, int width) => viewportLightAngle.Value = Math.Clamp(
        viewportLightAngle.Value + delta * 360m / Math.Max(1, width), viewportLightAngle.Minimum, viewportLightAngle.Maximum);

    private void UpdateViewportOverlays()
    {
        bool hasScene = HasViewportScene;
        bool sculpting = sculptSession is not null;
        bool overlays = !sculpting || sculptOverlaysVisible;
        RefreshViewportBackgroundControls();
        RefreshViewportBoneControls();
        string? info = null, keys = null;
        bool showStatus = hasScene && overlays && viewportStatusInfo.Checked;
        var nextStatus = (showStatus ? worker?.RenderStatus : null, viewportAppearance, fusionEditor is not null,
            showStatus ? worker?.PresentedRendering : null);
        if (displayedStatus != nextStatus)
        {
            displayedStatus = nextStatus;
            displayedStatusText = displayedStatus.Frame?.Describe(displayedStatus.Fusion, displayedStatus.Appearance,
                displayedStatus.Rendering);
        }
        info = displayedStatusText;
        if (hasScene && overlays && viewportShortcutInfo.Checked)
        {
            keys = "操控提示\n左键环绕 · 中键平移\n右键缩放 · L + 左键转灯" +
                "\nCtrl+Alt+左键选环绕中心\nCtrl+1–4 存机位 · 1–4 回到" +
                "\nAlt+2 线框 · Alt+3 无光照 · Alt+4 光照";
            if (headEditor is { Sculpt: false })
                keys += "\nQ 选择 · W 移动 · E 旋转 · R 缩放";
            else if (headEditor is { Sculpt: true })
                keys += "\nCtrl + 单击切换雕刻点";
            else if (fusionEditor is not null)
                keys += "\nShift 同类 · Shift+Ctrl 头身联动";
            else if (BlenderSculptNavigation)
                keys = "左键雕刻 · Shift 左键平滑\n中键环绕 · Shift 中键平移 · Ctrl 中键缩放\n" +
                    string.Join(" · ", new[] { SculptCommand.Radius, SculptCommand.Strength, SculptCommand.Display }
                        .Select(sculptKeymap.Definition)
                        .Select(binding => $"{SculptKeymap.Label(sculptKeymap.Key(binding))} {binding.Label}"));
        }
        var background = viewportLighting.BackgroundRgb is { } rgb ? ViewportBackgroundPicker.FromRgb(rgb) : viewportLighting.Preset switch
        {
            ViewportLighting.Soft => Color.FromArgb(59, 64, 71),
            ViewportLighting.Rim => Color.FromArgb(13, 15, 19),
            >= ViewportLighting.CreatorStudio => Color.FromArgb(74, 74, 74),
            _ => StudioStyle.Canvas
        };
        viewportLayout.SetOverlays(info, keys, hasScene && overlays && (viewportAxisInfo.Checked || sculpting),
            camera, background, sculpting);
    }
}
