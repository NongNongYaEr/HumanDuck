using System.Globalization;

namespace HumanDuck;

internal sealed class PreviewAnimationPanel : UserControl
{
    private readonly ComboBox clip = new() { Name = "animationClip", AccessibleName = "本地片段",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly ComboBox face = new() { Name = "animationFaceTrack", AccessibleName = "面部动画",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly ComboBox body = new() { Name = "animationBodyTrack", AccessibleName = "身体动画",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly Button reverse = StudioStyle.Button("◀");
    private readonly Button play = StudioStyle.Button("▶", primary: true);
    private readonly Button stop = StudioStyle.Button("■");
    private readonly Button importFace = StudioStyle.Button("导入 UE 面部曲线");
    private readonly Button importBody = StudioStyle.Button("导入 UE 身体动画");
    private readonly Button retargetBody = StudioStyle.Button("用 IK Retargeter 导入…");
    private readonly Button close = StudioStyle.Button("返回编辑");
    private readonly ComboBox speed = new() { Name = "animationSpeed", AccessibleName = "播放速度",
        DropDownStyle = ComboBoxStyle.DropDown, Width = 80, MaxLength = 12 };
    private readonly CheckBox loop = new StudioCheckBox() { Name = "animationLoop", Text = "循环", AutoSize = true, Checked = true };
    private readonly AnimationTimeline seek = new();
    private readonly Label description = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label time = StudioStyle.Label("00:00.00 / 00:00.00", StudioStyle.Accent);
    private readonly Label status = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ToolTip clipTips = new();
    private readonly ComboBox controller = new() { Name = "animationController", AccessibleName = "动画控制器",
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top };
    private readonly TableLayoutPanel localFields = new() { ColumnCount = 1, Dock = DockStyle.Top, AutoSize = true };
    private readonly CheckBox showGrooms = new StudioCheckBox() { Name = "animationShowGrooms", Text = "显示毛发", Checked = true, AutoSize = true };
    private readonly CheckBox showClothing = new StudioCheckBox() { Name = "animationShowClothing", Text = "显示服装", Checked = true, AutoSize = true };
    internal LiveFacePreviewPanel LiveFace { get; } = new();
    private bool updating;
    private bool updatingVisibility;
    private double duration;

    internal event Action? ClipChanged, TracksChanged, ImportFaceRequested, ImportBodyRequested, StopRequested, CloseRequested,
        ScrubCompleted, RetargetBodyRequested;
    internal event Action<bool>? TogglePlaybackRequested;
    internal event Action<double>? SeekRequested, SpeedChanged;
    internal event Action<bool>? LoopChanged;
    internal event Action? ControllerChanged;
    internal event Action<ViewportWardrobeVisibility>? WardrobeVisibilityChanged;
    internal string? SelectedClipId => Selected(clip)?.Id;
    internal PreviewAnimationTracks Tracks => new(Selected(face), Selected(body));
    internal bool Loop => loop.Checked;
    internal double Speed { get; private set; } = 1;
    internal bool IsScrubbing => seek.Scrubbing;
    internal bool UsesLiveFace => controller.SelectedIndex == 1;
    internal Control PlaybackStrip { get; }

    private static PreviewAnimationClip? Selected(ComboBox box) => (box.SelectedItem as ClipEntry)?.Clip;

    private sealed record ClipEntry(PreviewAnimationClip? Clip, string EmptyName = "关闭（中性）")
    {
        public override string ToString() => Clip?.Name ?? EmptyName;
    }

    internal PreviewAnimationPanel()
    {
        Name = "previewAnimationPanel";
        AccessibleName = "本地动画预览";
        Dock = DockStyle.Fill;
        BackColor = BodyParameterStyle.Panel;
        ForeColor = StudioStyle.Text;
        reverse.Name = "animationReversePause";
        play.Name = "animationPlayPause";
        stop.Name = "animationStop";
        importFace.Name = "animationImportUnrealFace";
        importBody.Name = "animationImportUnrealBody";
        retargetBody.Name = "animationRetargetUnrealBody";
        close.Name = "animationClose";
        status.Name = "animationSourceStatus";
        time.Name = "animationTime";
        time.AccessibleName = "当前时间和片段长度";
        PlaybackStrip = CreatePlaybackStrip();
        EnabledChanged += (_, _) => PlaybackStrip.Enabled = Enabled;
        Disposed += (_, _) => clipTips.Dispose();
        foreach (var control in new[] { clip, face, body, speed, controller })
            StudioStyle.Input(control);
        clip.DropDown += (_, _) => FitRetargetChoices(clip);
        body.DropDown += (_, _) => FitRetargetChoices(body);
        controller.Items.AddRange(["动画片段", "Live Link（ARKit）"]);
        controller.SelectedIndex = 0;
        speed.Items.AddRange(["0.25", "0.5", "1", "1.5", "2"]);
        speed.SelectedIndex = 2;
        loop.Margin = new(8, 6, 0, 0);

        var fields = new TableLayoutPanel { ColumnCount = 1, Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new(12, 11, 12, 8) };
        fields.ColumnStyles.Add(new(SizeType.Percent, 100));
        localFields.ColumnStyles.Add(new(SizeType.Percent, 100));
        fields.Controls.Add(StudioStyle.Heading("预览场景设置", 13), 0, fields.RowCount++);
        fields.Controls.Add(StudioStyle.Label("动画控制器", StudioStyle.Muted), 0, fields.RowCount++);
        controller.Margin = new(0, 4, 0, 10);
        fields.Controls.Add(controller, 0, fields.RowCount++);
        fields.Controls.Add(localFields, 0, fields.RowCount++);
        fields.Controls.Add(LiveFace, 0, fields.RowCount++);
        fields.Controls.Add(StudioStyle.Label("预览可见性", StudioStyle.Muted), 0, fields.RowCount++);
        fields.Controls.Add(Row(showGrooms, showClothing), 0, fields.RowCount++);
        showGrooms.CheckedChanged += (_, _) => ChangeWardrobeVisibility();
        showClothing.CheckedChanged += (_, _) => ChangeWardrobeVisibility();
        Add(StudioStyle.Label("本地动画预置", StudioStyle.Muted), 3);
        Add(clip, 10);
        Add(StudioStyle.Label("面部动画", StudioStyle.Text), 3);
        Add(face, 8);
        Add(importFace, 8);
        Add(StudioStyle.Label("身体动画", StudioStyle.Text), 3);
        Add(body, 8);
        Add(importBody, 8);
        Add(retargetBody, 8);
        Add(description, 10);
        var rate = StudioStyle.Label("播放倍率 ×", StudioStyle.Text);
        rate.Margin = new(0, 6, 6, 0);
        Add(Row(rate, speed, loop), 8);
        Add(status, 9);
        fields.Dock = DockStyle.None;
        var scroll = new BodyParameterScroller(fields);
        Controls.Add(scroll);
        var footer = Row(close);
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new(9, 3, 9, 3);
        footer.BackColor = BodyParameterStyle.Group;
        Controls.Add(footer);
        scroll.ClientSizeChanged += (_, _) =>
        {
            int width = Math.Max(1, scroll.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
            fields.MinimumSize = new(width, 0);
            description.MaximumSize = status.MaximumSize = new(Math.Max(1, width - fields.Padding.Horizontal), 0);
            LiveFace.SetTextWidth(Math.Max(1, width - fields.Padding.Horizontal));
        };
        controller.SelectedIndexChanged += (_, _) =>
        {
            UpdateControllerView();
            ControllerChanged?.Invoke();
        };
        UpdateControllerView();

        clip.SelectedIndexChanged += (_, _) =>
        {
            if (!updating && SelectedClipId is not null)
                ClipChanged?.Invoke();
            DescribeTracks();
        };
        face.SelectedIndexChanged += (_, _) => ChangeTracks();
        body.SelectedIndexChanged += (_, _) => ChangeTracks();
        reverse.Click += (_, _) => TogglePlaybackRequested?.Invoke(true);
        importFace.Click += (_, _) => ImportFaceRequested?.Invoke();
        importBody.Click += (_, _) => ImportBodyRequested?.Invoke();
        retargetBody.Click += (_, _) => RetargetBodyRequested?.Invoke();
        play.Click += (_, _) => TogglePlaybackRequested?.Invoke(false);
        stop.Click += (_, _) => StopRequested?.Invoke();
        close.Click += (_, _) => CloseRequested?.Invoke();
        speed.SelectedIndexChanged += (_, _) =>
        {
            if (speed.SelectedIndex >= 0)
                CommitSpeed();
        };
        speed.Validated += (_, _) => CommitSpeed();
        speed.KeyDown += (_, e) =>
        {
            if (e.KeyCode is not (Keys.Enter or Keys.Escape) || speed.DroppedDown)
                return;
            e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.Enter)
                CommitSpeed();
            else
                RestoreSpeedText();
        };
        loop.CheckedChanged += (_, _) => LoopChanged?.Invoke(Loop);
        seek.PositionChanged += seconds =>
        {
            DisplayTime(seconds);
            SeekRequested?.Invoke(seconds);
        };
        seek.ScrubCompleted += () => ScrubCompleted?.Invoke();
        Display(0, 0, playing: false, reversed: false, canPlay: false, canStop: false);
        SetStatus("选择本地片段后可播放或拖动时间。");

        void Add(Control control, int gap)
        {
            control.Margin = new(0, 0, 0, gap);
            localFields.Controls.Add(control, 0, localFields.RowCount++);
        }
    }

    internal void ResetController(bool canUseLiveFace)
    {
        controller.SelectedIndex = 0;
        controller.Enabled = canUseLiveFace;
        UpdateControllerView();
    }

    internal void RefreshPlaybackStrip(bool previewOpen) => PlaybackStrip.Visible = previewOpen && !UsesLiveFace;

    internal void SetWardrobeVisibility(ViewportWardrobeVisibility visibility)
    {
        updatingVisibility = true;
        try
        {
            showGrooms.Checked = visibility.HasFlag(ViewportWardrobeVisibility.Grooms);
            showClothing.Checked = visibility.HasFlag(ViewportWardrobeVisibility.Clothing);
        }
        finally { updatingVisibility = false; }
    }

    private void ChangeWardrobeVisibility()
    {
        if (updatingVisibility)
            return;
        var grooms = showGrooms.Checked ? ViewportWardrobeVisibility.Grooms : ViewportWardrobeVisibility.None;
        var clothing = showClothing.Checked ? ViewportWardrobeVisibility.Clothing : ViewportWardrobeVisibility.None;
        WardrobeVisibilityChanged?.Invoke(grooms | clothing);
    }

    private void UpdateControllerView()
    {
        localFields.Visible = !UsesLiveFace;
        LiveFace.Visible = UsesLiveFace;
    }

    private Control CreatePlaybackStrip()
    {
        var strip = new TableLayoutPanel { Name = "animationPlaybackStrip", AccessibleName = "动画播放栏",
            Dock = DockStyle.Bottom, Height = 44, Visible = false, BackColor = StudioStyle.Surface,
            Padding = new(6, 5, 6, 5), RowCount = 1, ColumnCount = 5 };
        strip.ColumnStyles.Add(new(SizeType.Percent, 100));
        strip.ColumnStyles.Add(new(SizeType.AutoSize));
        strip.ColumnStyles.Add(new(SizeType.AutoSize));
        strip.ColumnStyles.Add(new(SizeType.AutoSize));
        strip.ColumnStyles.Add(new(SizeType.AutoSize));
        strip.RowStyles.Add(new(SizeType.Percent, 100));
        time.Anchor = AnchorStyles.None;
        time.Margin = new(8, 0, 8, 0);
        var tooltips = new ToolTip();
        stop.AccessibleName = "停止并恢复编辑姿势";
        tooltips.SetToolTip(stop, stop.AccessibleName);
        foreach (var button in new[] { reverse, play, stop })
        {
            button.AutoSize = false;
            button.Padding = Padding.Empty;
            button.Margin = new(0, 0, 4, 0);
            button.Width = 32;
            button.Dock = DockStyle.Fill;
        }
        foreach (var (button, action) in new[] { (reverse, "倒放"), (play, "播放") })
        {
            UpdateTransportName();
            button.TextChanged += (_, _) => UpdateTransportName();

            void UpdateTransportName()
            {
                button.AccessibleName = button.Text == "Ⅱ" ? "暂停" : action;
                tooltips.SetToolTip(button, button.AccessibleName);
            }
        }
        strip.Disposed += (_, _) => tooltips.Dispose();
        strip.Controls.Add(seek, 0, 0);
        strip.Controls.Add(time, 1, 0);
        strip.Controls.Add(reverse, 2, 0);
        strip.Controls.Add(play, 3, 0);
        strip.Controls.Add(stop, 4, 0);
        return strip;
    }

    internal void SetClips(IReadOnlyList<PreviewAnimationClip> clips, PreviewAnimationClip initial)
    {
        updating = true;
        try
        {
            Populate(clip, clips, "独立轨道");
            Populate(face, clips.Where(item => item.Scope != PreviewAnimationScope.Body));
            Populate(body, clips.Where(item => item.Scope != PreviewAnimationScope.Face));
            body.Enabled = body.Items.Count > 1;
        }
        finally { updating = false; }
        SelectPreset(initial);

        static void Populate(ComboBox box, IEnumerable<PreviewAnimationClip> options, string? emptyName = null)
        {
            box.BeginUpdate();
            try
            {
                box.Items.Clear();
                box.Items.Add(emptyName is null ? new ClipEntry(null) : new ClipEntry(null, emptyName));
                box.Items.AddRange(options.Select(item => new ClipEntry(item)).ToArray());
            }
            finally { box.EndUpdate(); }
        }
    }

    internal void SelectPreset(PreviewAnimationClip preset)
    {
        var tracks = PreviewAnimationTracks.FromClip(preset);
        updating = true;
        try
        {
            Select(clip, preset);
            Select(face, tracks.Face);
            Select(body, tracks.Body);
        }
        finally { updating = false; }
        DescribeTracks();

        static void Select(ComboBox box, PreviewAnimationClip? value)
        {
            box.SelectedIndex = value is null ? 0 : box.Items.IndexOf(new ClipEntry(value));
        }
    }

    internal void EnableUnrealImport(bool faceEnabled, bool bodyEnabled)
    {
        importFace.Enabled = faceEnabled;
        importBody.Enabled = retargetBody.Enabled = bodyEnabled;
    }

    internal void AddUnrealClip(PreviewAnimationClip source)
    {
        updating = true;
        try
        {
            var item = new ClipEntry(source);
            var track = source.Scope == PreviewAnimationScope.Body ? body : face;
            clip.Items.Add(item);
            track.Items.Add(item);
            clip.SelectedIndex = 0;
            track.SelectedItem = item;
        }
        finally { updating = false; }
        DescribeTracks();
    }

    internal void Display(double seconds, double duration, bool playing, bool reversed, bool canPlay, bool canStop)
    {
        this.duration = double.IsFinite(duration) && duration > 0 ? duration : 0;
        seconds = double.IsFinite(seconds) ? Math.Clamp(seconds, 0, this.duration) : 0;
        play.Enabled = reverse.Enabled = playing || canPlay;
        stop.Enabled = canStop;
        seek.Enabled = canPlay && this.duration > 0;
        play.Text = playing && !reversed ? "Ⅱ" : "▶";
        reverse.Text = playing && reversed ? "Ⅱ" : "◀";
        seek.Display(seconds, this.duration);
        DisplayTime(seek.Position);
    }

    internal void SetStatus(string message, bool error = false)
    {
        status.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
        status.Text = message;
    }

    private void ChangeTracks()
    {
        if (updating)
            return;
        clip.SelectedIndex = 0;
        DescribeTracks();
        TracksChanged?.Invoke();
    }

    private void DescribeTracks()
    {
        var tracks = Tracks;
        string clock = tracks.Body is not null ? "身体轨道决定时长。" : tracks.Face is not null ? "面部轨道决定时长。" : "两条轨道均已关闭。";
        description.Text = Selected(clip) is { } preset ? $"{preset.Description}\n{clock}" : clock;
        if (body.Items.Count == 1)
            description.Text += "\n当前仅有头部绑定。";
        UpdateClipTip(clip);
        UpdateClipTip(body);
    }

    private void UpdateClipTip(ComboBox box)
    {
        var motion = Selected(box)?.UnrealBody;
        clipTips.SetToolTip(box, motion?.Retargeter is { } mapping ?
            $"源动画  {motion.Package}\nIK Retargeter  {mapping}" : null);
    }

    private static void FitRetargetChoices(ComboBox box)
    {
        int width = box.Width;
        foreach (ClipEntry entry in box.Items)
        {
            if (entry.Clip?.UnrealBody?.Retargeter is not null)
                width = Math.Max(width, TextRenderer.MeasureText(entry.ToString(), box.Font).Width +
                    box.LogicalToDeviceUnits(12) + SystemInformation.VerticalScrollBarWidth);
        }
        box.DropDownWidth = Math.Clamp(width, box.Width, Math.Max(box.Width, Screen.FromControl(box).WorkingArea.Width));
    }

    private void CommitSpeed()
    {
        string text = speed.Text.Trim();
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && double.IsFinite(value))
        {
            double previous = Speed;
            Speed = Math.Clamp(value, .05, 10);
            if (Speed != previous)
                SpeedChanged?.Invoke(Speed);
        }
        RestoreSpeedText();
    }

    private void RestoreSpeedText()
    {
        string text = Speed.ToString(CultureInfo.CurrentCulture);
        if (speed.Text != text)
            speed.Text = text;
    }

    private void DisplayTime(double seconds) => time.Text = $"{FormatTime(seconds)} / {FormatTime(duration)}";

    private static string FormatTime(double seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Min(seconds, 86_400));
        return $"{(int)value.TotalMinutes:00}:{value.Seconds:00}.{value.Milliseconds / 10:00}";
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true };
        row.Controls.AddRange(controls);
        return row;
    }

    private sealed class AnimationTimeline : Control
    {
        private double duration;
        internal double Position { get; private set; }
        internal bool Scrubbing { get; private set; }
        internal event Action<double>? PositionChanged;
        internal event Action? ScrubCompleted;

        internal AnimationTimeline()
        {
            Name = "animationSeek";
            AccessibleName = "动画时间标尺（秒）";
            AccessibleRole = AccessibleRole.Slider;
            BackColor = StudioStyle.Canvas;
            Dock = DockStyle.Fill;
            TabStop = true;
            Margin = Padding.Empty;
            SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        private Rectangle Ruler => Rectangle.Inflate(ClientRectangle, -LogicalToDeviceUnits(6), -1);

        internal void Display(double seconds, double length)
        {
            double position = Scrubbing && Enabled ? Position : seconds;
            if (duration == length && Position == position)
                return;
            duration = length;
            Position = position;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var ruler = Ruler;
            if (ruler.Width < 2 || ruler.Height < 2)
                return;
            using var rule = new Pen(StudioStyle.Border);
            e.Graphics.DrawRectangle(rule, Rectangle.Inflate(ClientRectangle, -1, -1));
            if (duration > 0)
            {
                double step = Math.Max(.25, Math.Ceiling(duration * LogicalToDeviceUnits(45) / ruler.Width * 4) / 4);
                int baseline = ruler.Bottom - 2;
                Color label = Enabled ? StudioStyle.Muted : StudioStyle.Quiet;
                for (double tick = 0; tick < duration; tick += step / 2)
                {
                    int x = ruler.Left + (int)Math.Round(tick * ruler.Width / duration);
                    bool major = Math.Round(tick / (step / 2)) % 2 == 0;
                    e.Graphics.DrawLine(rule, x, baseline, x, baseline - LogicalToDeviceUnits(major ? 9 : 5));
                    if (major && x + LogicalToDeviceUnits(27) < ClientSize.Width)
                        TextRenderer.DrawText(e.Graphics, $"{tick:0.##}", Font, new Point(x + 2, 2), label,
                            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                }
                int marker = ruler.Left + (int)Math.Round(Position * ruler.Width / duration);
                using var head = new Pen(Enabled ? Color.FromArgb(218, 81, 80) : StudioStyle.Quiet, LogicalToDeviceUnits(2));
                e.Graphics.DrawLine(head, marker, ruler.Top + 1, marker, baseline);
            }
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -2, -2));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
                return;
            Focus();
            Capture = true;
            Scrubbing = Capture;
            SeekAt(e.X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Scrubbing)
                SeekAt(e.X);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !Scrubbing)
                return;
            SeekAt(e.X);
            Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Scrubbing || Capture)
                return;
            Scrubbing = false;
            ScrubCompleted?.Invoke();
        }

        protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is
            Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            double next = e.KeyCode switch
            {
                Keys.Left => Position - .05,
                Keys.Right => Position + .05,
                Keys.PageDown => Position - .5,
                Keys.PageUp => Position + .5,
                Keys.Home => 0,
                Keys.End => duration,
                _ => Position
            };
            SetPosition(next);
        }

        private void SeekAt(int x) => SetPosition(duration * (x - Ruler.Left) / Math.Max(1, Ruler.Width));

        private void SetPosition(double seconds)
        {
            double position = Math.Clamp(seconds, 0, duration);
            if (Position == position)
                return;
            Position = position;
            Invalidate();
            PositionChanged?.Invoke(Position);
        }
    }
}
