using System.Drawing;

namespace HumanDuck;

internal sealed class FusionViewportLayout : Panel
{
    private readonly Panel result;
    private readonly Label[] headings;
    private readonly Panel fusionToolbar = new() { BackColor = StudioStyle.Surface };
    private readonly FlowLayoutPanel cameraBar = new() { Name = "fusionFramingBar", BackColor = StudioStyle.Surface, WrapContents = false };
    private readonly RadioButton[] cameraChoices;
    private readonly FusionFeedback feedback = new();
    private readonly CheckBox points = new StudioCheckBox() { Text = "融合点", Checked = true, Appearance = Appearance.Button,
        FlatStyle = FlatStyle.Flat, AutoSize = true, MinimumSize = new Size(65, 35), TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = StudioStyle.Accent, Margin = new Padding(6, 0, 0, 0) };
    private readonly FusionPlaybackBar playback = new();
    private readonly Button fusionDataToggle = StudioStyle.Button("配比");
    private readonly ViewportOverlay statusOverlay = new("viewportStatusOverlay");
    private readonly ViewportOverlay shortcutOverlay = new("viewportShortcutOverlay");
    private readonly ViewportOverlay axisOverlay = new("viewportAxisOverlay", axis: true);
    private readonly FaceTrackingThumbnail trackingThumbnail = new();
    private readonly Label lumenNotice = new()
    {
        Name = "viewportLumenNotice", BackColor = StudioStyle.Canvas, ForeColor = StudioStyle.Text,
        TextAlign = ContentAlignment.MiddleCenter, Visible = false
    };
    private bool showStatusOverlay, showShortcutOverlay, showAxisOverlay;
    private bool sculptAxisOverlay;
    private ToolStrip? viewportToolbar;
    private Control? sculptTools;
    private FusionDataPanel? fusionData;
    private FusionSourcePicker? fusionSources;
    private bool showDockedFusionData = true, showFusionDrawer;
    private bool showSculptTools;
    private Control? faceTrackingView;
    private Control? lumenPreviewView;
    private Control? embeddedLumenSurface;
    private bool showEmbeddedLumen;
    private bool requireUnrealViewport;
    private bool keepLumenInput;
    private Rectangle? lumenInputBounds;
    private bool comparing;
    private FusionFraming framing;
    internal bool ShowReferences { get; private set; }
    internal Panel First { get; } = ReferencePanel("fusionViewA");
    internal Panel Second { get; } = ReferencePanel("fusionViewB");
    internal FusionPreviewPose Pose => playback.Pose;
    internal bool ShowPoints => points.Checked;
    internal FusionFeedback Feedback => feedback;
    internal event Action<FusionFraming>? FrameRequested;
    internal event Action? PoseChanged;
    internal event Action? PointsVisibilityChanged;
    internal event Action? FaceTrackingThumbnailClicked;
    internal event Action<CameraView>? SculptAxisRequested;
    internal event Action? SculptProjectionRequested;

    internal void EnableTools(bool enabled) => fusionToolbar.Enabled = playback.Enabled = enabled;

    internal void MountToolbar(ToolStrip toolbar)
    {
        viewportToolbar = toolbar;
        toolbar.Dock = DockStyle.None;
        Controls.Add(toolbar);
        ArrangeViews();
    }

    internal void MountSculptTools(Control tools)
    {
        sculptTools = tools;
        tools.Visible = false;
        Controls.Add(tools);
    }

    internal void ShowSculptTools(bool show)
    {
        if (showSculptTools == show)
            return;
        showSculptTools = show;
        ArrangeViews();
    }

    internal void MountFusionWorkbench(FusionSourcePicker sources, FusionDataPanel data)
    {
        fusionSources = sources;
        fusionData = data;
        sources.Dock = DockStyle.None;
        sources.Visible = data.Visible = false;
        fusionToolbar.Controls.Add(sources);
        Controls.Add(data);
        fusionToolbar.Controls.Add(fusionDataToggle);
        fusionDataToggle.Name = "fusionDataToggle";
        fusionDataToggle.AutoSize = false;
        fusionDataToggle.Padding = Padding.Empty;
        fusionDataToggle.AccessibleName = "显示或收起融合配比";
        fusionDataToggle.Click += (_, _) => SetFusionDataVisible(!FusionDataVisible);
        data.CloseRequested += () => SetFusionDataVisible(false);
    }

    private bool FusionDataFits => ClientSize.Width >= LogicalToDeviceUnits(760);
    private bool FusionDataVisible => comparing && !ShowReferences && (FusionDataFits ? showDockedFusionData : showFusionDrawer);

    internal void OpenFusionData() => SetFusionDataVisible(true);

    internal bool CloseFusionDrawer()
    {
        if (FusionDataFits || !FusionDataVisible)
            return false;
        SetFusionDataVisible(false);
        return true;
    }

    private void SetFusionDataVisible(bool visible)
    {
        if (!comparing || ShowReferences)
            return;
        if (FusionDataFits)
            showDockedFusionData = visible;
        else
            showFusionDrawer = visible;
        ArrangeViews();
        if (!visible)
            (embeddedLumenSurface is { Visible: true } surface ? surface : result).Focus();
    }

    internal void SetFaceTrackingView(Control? view)
    {
        if (faceTrackingView is not null)
            Controls.Remove(faceTrackingView);
        faceTrackingView = view;
        if (view is not null)
        {
            Controls.Add(view);
            view.BringToFront();
            viewportToolbar?.BringToFront();
        }
        UpdateRenderSurfaceVisibility();
        ArrangeViews();
    }

    internal void SetLumenPreviewView(Control? view, bool keepInput = false)
    {
        keepInput &= view is not null;
        if (ReferenceEquals(lumenPreviewView, view) && keepLumenInput == keepInput)
            return;
        bool inputClipChanged = keepLumenInput != keepInput;
        keepLumenInput = keepInput;
        lumenInputBounds = null;
        if (!ReferenceEquals(lumenPreviewView, view))
        {
            if (lumenPreviewView is not null)
                Controls.Remove(lumenPreviewView);
            lumenPreviewView = view;
            if (view is not null)
            {
                Controls.Add(view);
                view.BringToFront();
                viewportToolbar?.BringToFront();
            }
        }
        UpdateRenderSurfaceVisibility();
        // Keep the input HWND alive for Win32 capture, while excluding every pixel of
        // its swap chain from the unified Lumen result above it.
        if (inputClipChanged)
            result.Region = keepInput ? new Region(Rectangle.Empty) : null;
        ArrangeViews();
    }

    internal void MountEmbeddedLumenSurface(Control surface)
    {
        embeddedLumenSurface = surface;
        Controls.Add(surface);
        ArrangeViews();
    }

    internal void RequireUnrealViewport(string message)
    {
        if (!requireUnrealViewport)
        {
            requireUnrealViewport = true;
            Controls.Add(lumenNotice);
        }
        lumenNotice.Text = message;
        UpdateRenderSurfaceVisibility();
    }

    internal void ShowEmbeddedLumenSurface(bool show)
    {
        if (showEmbeddedLumen == show)
            return;
        showEmbeddedLumen = show;
        UpdateRenderSurfaceVisibility();
        ArrangeViews();
    }

    private void UpdateRenderSurfaceVisibility()
    {
        bool embedded = showEmbeddedLumen && faceTrackingView is null && lumenPreviewView is null;
        result.Visible = faceTrackingView is null && !embedded &&
            (lumenPreviewView is null ? !requireUnrealViewport : keepLumenInput);
        lumenNotice.Visible = requireUnrealViewport && faceTrackingView is null && !embedded && lumenPreviewView is null;
        if (lumenNotice.Visible)
        {
            lumenNotice.BringToFront();
            viewportToolbar?.BringToFront();
        }
        if (embeddedLumenSurface is { } surface)
        {
            surface.Visible = embedded;
            if (embedded)
            {
                surface.BringToFront();
                statusOverlay.BringToFront();
                shortcutOverlay.BringToFront();
                axisOverlay.BringToFront();
                viewportToolbar?.BringToFront();
            }
        }
    }

    internal void SetLumenInputBounds(Rectangle imageBounds)
    {
        if (!keepLumenInput || lumenPreviewView is null || lumenInputBounds == imageBounds)
            return;
        lumenInputBounds = imageBounds;
        PositionResult(lumenPreviewView.Bounds);
    }

    internal void SetFaceTrackingThumbnail(Image? image, bool tracing, bool enabled)
    {
        string label = tracing ? "3D 视图" : "2D 面部追踪";
        if (ReferenceEquals(trackingThumbnail.Preview, image) && trackingThumbnail.Text == label &&
            trackingThumbnail.Enabled == enabled)
            return;
        trackingThumbnail.Preview = image;
        trackingThumbnail.Text = label;
        trackingThumbnail.AccessibleName = "切换到 " + label;
        trackingThumbnail.Enabled = enabled;
        ArrangeTrackingThumbnail();
        trackingThumbnail.Invalidate();
    }

    internal void SetOverlays(string? status, string? shortcuts, bool axis, Camera camera, Color background, bool sculptAxes = false)
    {
        showStatusOverlay = status is not null;
        showShortcutOverlay = shortcuts is not null;
        showAxisOverlay = axis;
        sculptAxisOverlay = sculptAxes;
        if (status is not null)
            statusOverlay.ShowText(status, background);
        if (shortcuts is not null)
            shortcutOverlay.ShowText(shortcuts, background);
        if (axis)
            axisOverlay.ShowAxis(camera, background, sculptAxes);
        ArrangeOverlays();
    }

    internal void ShowFraming(FusionFraming framing)
    {
        this.framing = framing;
        cameraChoices[(int)framing].Checked = true;
        points.Enabled = framing != FusionFraming.Neck;
        feedback.ShowContext(framing, ShowPoints);
    }

    internal void SetReferencesVisible(bool visible)
    {
        ShowReferences = comparing && visible;
        First.Visible = Second.Visible = headings[0].Visible = headings[1].Visible = ShowReferences;
        ArrangeViews();
    }

    internal FusionViewportLayout(Panel result)
    {
        this.result = result;
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Border;
        headings = [
            Heading(StudioStyle.First, StudioStyle.Raised),
            Heading(StudioStyle.Second, StudioStyle.Raised),
            Heading(StudioStyle.Accent, Color.FromArgb(36, 63, 66))
        ];
        cameraChoices = new RadioButton[3];
        foreach (var (title, view) in new[] { ("整身", FusionFraming.Whole), ("五官", FusionFraming.Face),
            ("头颈", FusionFraming.Neck) })
        {
            var choice = StudioStyle.Choice(title, view == FusionFraming.Face);
            choice.AccessibleName = "同步取景 " + title;
            choice.Click += (_, _) => FrameRequested?.Invoke(view);
            cameraChoices[(int)view] = choice;
            cameraBar.Controls.Add(choice);
        }
        points.FlatAppearance.BorderColor = StudioStyle.Border;
        points.FlatAppearance.CheckedBackColor = Color.FromArgb(36, 72, 71);
        points.CheckedChanged += (_, _) =>
        {
            feedback.ShowContext(framing, ShowPoints);
            PointsVisibilityChanged?.Invoke();
        };
        cameraBar.Controls.Add(points);
        fusionToolbar.Controls.Add(cameraBar);
        fusionToolbar.Controls.Add(feedback);
        feedback.BringToFront();
        playback.PoseChanged += () => PoseChanged?.Invoke();
        result.Dock = DockStyle.None;
        axisOverlay.AccessibleName = "视口坐标轴";
        axisOverlay.AxisRequested += view => SculptAxisRequested?.Invoke(view);
        axisOverlay.ProjectionRequested += () => SculptProjectionRequested?.Invoke();
        trackingThumbnail.Click += (_, _) => FaceTrackingThumbnailClicked?.Invoke();
        Controls.AddRange([First, Second, .. headings, result, fusionToolbar, playback, statusOverlay, shortcutOverlay, axisOverlay, trackingThumbnail]);
        foreach (var overlay in new[] { statusOverlay, shortcutOverlay, axisOverlay })
            overlay.BringToFront();
        SetComparison(null, null);
    }

    internal void SetComparison(string? first, string? second)
    {
        comparing = first is not null && second is not null;
        feedback.Reset();
        UpdateSourceNames(first, second);
        headings[2].Text = "融合结果";
        ShowFraming(FusionFraming.Face);
        points.Checked = true;
        playback.Reset();
        fusionToolbar.Visible = playback.Visible = comparing;
        headings[2].Visible = comparing;
        if (!comparing)
        {
            showDockedFusionData = true;
            showFusionDrawer = false;
        }
        SetReferencesVisible(false);
    }

    internal void UpdateSourceNames(string? first, string? second)
    {
        headings[0].Text = $"A  ·  {first}";
        headings[1].Text = $"B  ·  {second}";
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (headings is not null)
            ArrangeViews();
    }

    private void ArrangeViews()
    {
        int header = viewportToolbar is null ? 0 : LogicalToDeviceUnits(36);
        viewportToolbar?.SetBounds(0, 0, ClientSize.Width, header);
        faceTrackingView?.SetBounds(0, header, ClientSize.Width, Math.Max(1, ClientSize.Height - header));
        int shelfWidth = 0;
        if (fusionData is { } data)
            data.Visible = FusionDataVisible;
        if (fusionSources is { } sources)
            sources.Visible = comparing && !ShowReferences && ClientSize.Width >= LogicalToDeviceUnits(505);
        fusionDataToggle.Visible = comparing && !ShowReferences && fusionData is not null;
        if (sculptTools is { } tools)
        {
            bool show = showSculptTools && !comparing && faceTrackingView is null;
            if (show)
            {
                shelfWidth = Math.Min(LogicalToDeviceUnits(SculptToolShelf.LogicalWidth), Math.Max(0, ClientSize.Width - 1));
                tools.SetBounds(0, header, shelfWidth, Math.Max(1, ClientSize.Height - header));
            }
            tools.Visible = show;
        }
        if (!comparing)
        {
            var bounds = new Rectangle(shelfWidth, header, ClientSize.Width - shelfWidth, Math.Max(1, ClientSize.Height - header));
            if (lumenPreviewView is { } live)
                live.Bounds = bounds;
            PositionResult(bounds);
            ArrangeOverlays();
            return;
        }
        int gap = LogicalToDeviceUnits(2);
        int columns = ShowReferences ? 3 : 1;
        int preferredWidth = FusionDataFits
            ? Math.Clamp(ClientSize.Width * 30 / 100, LogicalToDeviceUnits(252), LogicalToDeviceUnits(316))
            : LogicalToDeviceUnits(252);
        int dataWidth = FusionDataVisible ? Math.Min(preferredWidth, Math.Max(0, ClientSize.Width - gap)) : 0;
        int viewWidth = ClientSize.Width - (FusionDataFits ? dataWidth : 0);
        int width = Math.Max(1, (viewWidth - (columns - 1) * gap) / columns);
        int cameraRow = LogicalToDeviceUnits(42);
        int right = ClientSize.Width - LogicalToDeviceUnits(8);
        if (fusionDataToggle.Visible)
        {
            int widthNeeded = LogicalToDeviceUnits(64);
            right -= widthNeeded;
            fusionDataToggle.SetBounds(right, LogicalToDeviceUnits(5), widthNeeded, LogicalToDeviceUnits(31));
            fusionDataToggle.BackColor = FusionDataVisible ? StudioStyle.Selected : StudioStyle.Raised;
            fusionDataToggle.ForeColor = FusionDataVisible ? StudioStyle.Accent : StudioStyle.Text;
        }
        if (fusionSources is { Visible: true } rail)
        {
            int widthNeeded = LogicalToDeviceUnits(82);
            right -= widthNeeded + LogicalToDeviceUnits(6);
            rail.SetBounds(right, LogicalToDeviceUnits(5), widthNeeded, LogicalToDeviceUnits(31));
        }
        cameraBar.Padding = new Padding(LogicalToDeviceUnits(8), LogicalToDeviceUnits(6), 0, 0);
        int choicesWidth = cameraChoices.Sum(choice => choice.Width + choice.Margin.Horizontal) + points.Width + points.Margin.Horizontal;
        int available = Math.Max(1, right - LogicalToDeviceUnits(4));
        int framingWidth = Math.Min(available, cameraBar.Padding.Left + choicesWidth + LogicalToDeviceUnits(2));
        cameraBar.SetBounds(0, 0, framingWidth, cameraRow);
        int feedbackLeft = framingWidth + LogicalToDeviceUnits(8);
        int feedbackWidth = available - feedbackLeft;
        bool stackFeedback = feedbackWidth < LogicalToDeviceUnits(112);
        int cameraHeight = cameraRow + (stackFeedback ? LogicalToDeviceUnits(28) : 0);
        fusionToolbar.SetBounds(0, header, ClientSize.Width, cameraHeight);
        if (stackFeedback)
            feedback.SetBounds(LogicalToDeviceUnits(8), cameraRow,
                Math.Max(1, ClientSize.Width - LogicalToDeviceUnits(16)), LogicalToDeviceUnits(25));
        else
            feedback.SetBounds(feedbackLeft, LogicalToDeviceUnits(8), feedbackWidth, LogicalToDeviceUnits(28));
        int playbackHeight = playback.HeightForWidth(ClientSize.Width);
        int captionTop = header + cameraHeight;
        int top = captionTop + (ShowReferences ? LogicalToDeviceUnits(28) : gap);
        int height = Math.Max(1, ClientSize.Height - top - playbackHeight);
        int left = (viewWidth - columns * width - (columns - 1) * gap) / 2;
        for (int i = 0; i < 2; i++)
            headings[i].SetBounds(left + i * (width + gap), captionTop, width, top - captionTop);
        First.SetBounds(left, top, width, height);
        Second.SetBounds(left + width + gap, top, width, height);
        int resultLeft = ShowReferences ? left + 2 * (width + gap) : left;
        headings[2].SetBounds(resultLeft, captionTop, width, top - captionTop);
        headings[2].Visible = ShowReferences;
        var resultBounds = new Rectangle(resultLeft, top, width, height);
        if (lumenPreviewView is { } preview)
            preview.Bounds = resultBounds;
        PositionResult(resultBounds);
        playback.SetBounds(0, top + height, ClientSize.Width, playbackHeight);
        ArrangeOverlays();
        if (fusionData is { Visible: true } sidebar)
        {
            sidebar.SetBounds(ClientSize.Width - dataWidth, captionTop, dataWidth, height + top - captionTop);
            sidebar.BringToFront();
        }
    }

    private void PositionResult(Rectangle bounds)
    {
        lumenNotice.Bounds = bounds;
        if (embeddedLumenSurface is { } surface)
            surface.Bounds = bounds;
        if (keepLumenInput && lumenInputBounds is { Width: > 0, Height: > 0 } local)
        {
            local.Offset(bounds.Location);
            result.Bounds = local;
        }
        else
            result.Bounds = bounds;
    }

    private void ArrangeTrackingThumbnail()
    {
        var target = faceTrackingView?.Bounds ?? result.Bounds;
        int margin = Math.Clamp(target.Width / 30, LogicalToDeviceUnits(8), LogicalToDeviceUnits(32));
        int width = Math.Min(LogicalToDeviceUnits(300), target.Width / 3);
        int height = width * 2 / 3;
        trackingThumbnail.Visible = lumenPreviewView is null && !showEmbeddedLumen && trackingThumbnail.Preview is not null && width >= LogicalToDeviceUnits(90) &&
            target.Height >= height + 2 * margin;
        if (!trackingThumbnail.Visible)
            return;
        trackingThumbnail.SetBounds(target.Right - margin - width, target.Bottom - margin - height, width, height);
        trackingThumbnail.BringToFront();
    }

    private void ArrangeOverlays()
    {
        ArrangeTrackingThumbnail();
        if (faceTrackingView is not null || lumenPreviewView is not null || lumenNotice.Visible)
        {
            statusOverlay.Visible = shortcutOverlay.Visible = axisOverlay.Visible = false;
            return;
        }
        int margin = LogicalToDeviceUnits(12), axisSize = LogicalToDeviceUnits(58);
        int infoWidth = LogicalToDeviceUnits(292), keysWidth = LogicalToDeviceUnits(213);
        int infoHeight = statusOverlay.MeasureTextHeight(infoWidth);
        statusOverlay.Visible = showStatusOverlay && result.Width >= LogicalToDeviceUnits(340) &&
            result.Height >= infoHeight + 2 * margin;
        shortcutOverlay.Visible = showShortcutOverlay && result.Width >= LogicalToDeviceUnits(650) &&
            result.Height >= LogicalToDeviceUnits(146);
        axisOverlay.Visible = showAxisOverlay && result.Height >= LogicalToDeviceUnits(200);
        statusOverlay.SetBounds(result.Left + margin, result.Top + margin, infoWidth, infoHeight);
        shortcutOverlay.SetBounds(result.Right - margin - keysWidth, result.Top + margin + (sculptAxisOverlay ? axisSize + margin : 0),
            keysWidth, LogicalToDeviceUnits(126));
        axisOverlay.SetBounds(sculptAxisOverlay ? result.Right - margin - axisSize : result.Left + margin,
            sculptAxisOverlay ? result.Top + margin : result.Bottom - margin - axisSize, axisSize, axisSize);
    }

    private sealed class FaceTrackingThumbnail : Button
    {
        internal Image? Preview { get; set; }

        internal FaceTrackingThumbnail()
        {
            Name = "fitViewportOtherView";
            Visible = false;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(StudioStyle.Surface);
            using var outline = new Pen(ClientRectangle.Contains(PointToClient(MousePosition)) && Enabled ?
                StudioStyle.Accent : StudioStyle.Border);
            graphics.DrawRectangle(outline, 0, 0, Width - 1, Height - 1);
            int gap = LogicalToDeviceUnits(5);
            int captionHeight = Font.Height + gap;
            TextRenderer.DrawText(graphics, Text, Font, new Rectangle(gap, 1, Width - 2 * gap, captionHeight),
                Enabled ? StudioStyle.Text : StudioStyle.Quiet,
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
            if (Preview is { } image)
            {
                var interior = Rectangle.FromLTRB(gap, captionHeight + 1, Width - gap, Height - gap);
                float scale = Math.Min(interior.Width / (float)image.Width, interior.Height / (float)image.Height);
                var size = new Size((int)(image.Width * scale), (int)(image.Height * scale));
                graphics.DrawImage(image, new Rectangle(interior.Left + (interior.Width - size.Width) / 2,
                    interior.Top + (interior.Height - size.Height) / 2, size.Width, size.Height));
            }
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(ClientRectangle, -2, -2));
        }
    }

    private static Panel ReferencePanel(string name) => new()
    {
        Name = name, BackColor = Color.FromArgb(26, 31, 38), TabStop = true
    };

    private static Label Heading(Color foreground, Color background) => new()
    {
        AutoEllipsis = true, BackColor = background, ForeColor = foreground,
        TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 5, 0)
    };
}

internal sealed class FusionPlaybackBar : Panel
{
    private readonly FlowLayoutPanel expressions = new() { WrapContents = false };
    private readonly Label expressionLabel = new() { Text = "同步表情", ForeColor = StudioStyle.Muted,
        AutoSize = true, Margin = new Padding(0, 7, 8, 0) };
    private readonly StudioTrackBar turn = new() { Name = "fusionHeadTurn", AccessibleName = "三栏同步转头",
        Minimum = BodyPose.Minimum(6), Maximum = BodyPose.Maximums[6], TickStyle = TickStyle.None,
        AutoSize = false, BackColor = StudioStyle.Surface };
    private readonly Label angle = StudioStyle.Label("0°", StudioStyle.Text);
    private readonly Button resetTurn = StudioStyle.Button("回正");
    private readonly Label turnLabel = StudioStyle.Label("转头", StudioStyle.Muted);
    private readonly RadioButton neutral;
    private FitCheckPose expression;
    private bool resetting;
    internal FusionPreviewPose Pose => new(expression, turn.Value);
    internal event Action? PoseChanged;

    internal FusionPlaybackBar()
    {
        BackColor = StudioStyle.Surface;
        expressions.Controls.Add(expressionLabel);
        neutral = AddExpression(FitCheckPose.Neutral);
        AddExpression(FitCheckPose.Blink);
        AddExpression(FitCheckPose.Jaw);
        AddExpression(FitCheckPose.Smile);
        turn.ValueChanged += (_, _) =>
        {
            angle.Text = $"{turn.Value}°";
            Changed();
        };
        resetTurn.AccessibleName = "同步转头回正";
        resetTurn.Click += (_, _) => turn.Value = 0;
        Controls.AddRange([expressions, turnLabel, turn, angle, resetTurn]);
    }

    internal void Reset()
    {
        resetting = true;
        neutral.Checked = true;
        turn.Value = 0;
        resetting = false;
    }

    internal int HeightForWidth(int width) => LogicalToDeviceUnits(TwoRows(width) ? 87 : 50);

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        int padding = LogicalToDeviceUnits(10);
        int rowHeight = LogicalToDeviceUnits(36);
        bool stacked = TwoRows(ClientSize.Width);
        int top = LogicalToDeviceUnits(7);
        expressionLabel.Visible = ClientSize.Width >= LogicalToDeviceUnits(355);
        int expressionWidth = expressions.GetPreferredSize(Size.Empty).Width;
        expressions.SetBounds(padding, top, expressionWidth, rowHeight);
        int left = stacked ? padding : 2 * padding + expressionWidth;
        int turnTop = stacked ? top + rowHeight + LogicalToDeviceUnits(1) : top;
        int trackStart = left + turnLabel.PreferredWidth + LogicalToDeviceUnits(6);
        int angleWidth = LogicalToDeviceUnits(39);
        int right = ClientSize.Width - padding;
        resetTurn.Location = new Point(right - resetTurn.PreferredSize.Width, turnTop);
        int angleLeft = resetTurn.Left - angleWidth;
        turnLabel.Location = new Point(left, turnTop + LogicalToDeviceUnits(7));
        turn.SetBounds(trackStart, turnTop + LogicalToDeviceUnits(3), Math.Max(1, angleLeft - trackStart),
            LogicalToDeviceUnits(29));
        angle.Location = new Point(angleLeft, turnLabel.Top);
    }

    private bool TwoRows(int width) => width < LogicalToDeviceUnits(630);

    private RadioButton AddExpression(FitCheckPose pose)
    {
        var choice = StudioStyle.Choice(FusionPreviewPose.Name(pose), pose == FitCheckPose.Neutral);
        choice.CheckedChanged += (_, _) =>
        {
            if (choice.Checked)
            {
                expression = pose;
                Changed();
            }
        };
        expressions.Controls.Add(choice);
        return choice;
    }

    private void Changed()
    {
        if (!resetting)
            PoseChanged?.Invoke();
    }
}
