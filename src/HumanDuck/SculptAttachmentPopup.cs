namespace HumanDuck;

[Flags]
internal enum SculptAttachmentSection { None = 0, Teeth = 1, Globes = 2, Lids = 4 }

internal sealed class SculptAttachmentPopup : Form
{
    private readonly ComboBox pose = new() { Name = "sculptAttachmentPose", AccessibleName = "观察姿态",
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    private readonly Button compare = StudioStyle.Button("查看原稿");
    private readonly Button accept = StudioStyle.Button("应用到雕刻稿", primary: true);
    private readonly Label state = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Dictionary<SculptAttachmentSection, CheckBox> toggles = [];
    private readonly Dictionary<SculptAttachmentSection, Label> details = [];
    private readonly bool hasRecommendations;

    internal bool Accepted { get; private set; }
    internal bool Original { get; private set; }
    internal SculptAttachmentSection Selection => toggles.Where(pair => pair.Value.Checked)
        .Aggregate(SculptAttachmentSection.None, (selection, pair) => selection | pair.Key);
    internal SculptPreviewPose Pose => ((PoseOption)pose.SelectedItem!).Pose;
    internal event Action? PreviewChanged;
    internal event Action<SculptAttachmentSection>? LocateRequested;

    internal sealed record Option(SculptAttachmentSection Section, string Name, string Detail, bool Available, bool Recommended,
        SculptPreviewPose Pose);
    private sealed record PoseOption(SculptPreviewPose Pose, string Name)
    {
        public override string ToString() => Name;
    }

    internal SculptAttachmentPopup(IReadOnlyList<Option> options, SculptPreviewPose initial)
    {
        Text = "眼口重新适配";
        Name = "sculptAttachmentPopup";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new(400, 0);
        StudioStyle.Dialog(this);
        hasRecommendations = options.Any(option => option.Recommended);
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            AutoSize = true, WrapContents = false, Padding = new(15) };
        foreach (var option in options)
        {
            var check = BodyParameterStyle.Toggle(option.Name, $"sculptAttachment{option.Section}", option.Recommended);
            check.Enabled = option.Recommended;
            check.Margin = new(0, 0, 8, 4);
            check.MinimumSize = new(126, 32);
            toggles.Add(option.Section, check);
            check.CheckedChanged += (_, _) => Changed();
            var locate = StudioStyle.Button("查看");
            locate.Name = $"sculptAttachmentView{option.Section}";
            locate.AccessibleName = $"查看{option.Name}";
            locate.Enabled = option.Available;
            locate.Click += (_, _) =>
            {
                SelectPose(option.Pose);
                LocateRequested?.Invoke(option.Section);
            };
            var detail = StudioStyle.Label(option.Detail, option.Recommended ? StudioStyle.Accent : StudioStyle.Muted);
            details.Add(option.Section, detail);
            detail.MaximumSize = new(370, 0);
            detail.Margin = new(2, 0, 0, 11);
            content.Controls.Add(Row(check, locate));
            content.Controls.Add(detail);
        }

        StudioStyle.Input(pose);
        pose.Items.AddRange([
            new PoseOption(SculptPreviewPose.Neutral, "中性"), new PoseOption(SculptPreviewPose.Jaw, "张嘴"),
            new PoseOption(SculptPreviewPose.Smile, "微笑"), new PoseOption(SculptPreviewPose.Blink, "闭眼")]);
        if (options.Any(option => option.Section == SculptAttachmentSection.Globes && option.Available))
            pose.Items.AddRange([new PoseOption(SculptPreviewPose.HalfBlink, "半眨"), new PoseOption(SculptPreviewPose.LookUp, "向上看"),
                new PoseOption(SculptPreviewPose.LookDown, "向下看")]);
        pose.SelectedIndex = 0;
        SelectPose(initial);
        pose.SelectedIndexChanged += (_, _) => Changed();
        compare.Name = "sculptAttachmentCompare";
        compare.Click += (_, _) =>
        {
            Original = !Original;
            compare.Text = Original ? "查看适配" : "查看原稿";
            Changed();
        };
        var caption = StudioStyle.Label("观察姿态", StudioStyle.Text);
        caption.Margin = new(0, 5, 8, 0);
        content.Controls.Add(Row(caption, pose, compare));
        state.Margin = new(0, 5, 0, 9);
        state.MaximumSize = new(370, 0);
        content.Controls.Add(state);
        accept.Name = "sculptAttachmentAccept";
        accept.Click += (_, _) => { Accepted = true; Close(); };
        var close = StudioStyle.Button("取消");
        close.Name = "sculptAttachmentCancel";
        close.Click += (_, _) => Close();
        content.Controls.Add(Row(accept, close));
        Controls.Add(content);
        SetPreviewReady(false);
    }

    internal void SetPreviewReady(bool ready, string? error = null)
    {
        accept.Enabled = ready && Selection != SculptAttachmentSection.None;
        compare.Enabled = Selection != SculptAttachmentSection.None;
        state.ForeColor = error is null ? StudioStyle.Muted : StudioStyle.Second;
        state.Text = error ?? (!ready ? "正在更新视口…" : Selection == SculptAttachmentSection.None
            ? (hasRecommendations ? "勾选要预览的项目。" : "当前没有适配建议，可切换姿态检查。")
            : Original ? "视口正在显示原稿。" : "视口正在显示勾选的适配预览。");
    }

    internal void SetDetail(SculptAttachmentSection section, string text) => details[section].Text = text;

    internal void Open(Form owner)
    {
        PerformLayout();
        var work = Screen.FromControl(owner).WorkingArea;
        Location = new(Math.Clamp(owner.Left + 16, work.Left, Math.Max(work.Left, work.Right - Width)),
            Math.Clamp(owner.Top + 96, work.Top, Math.Max(work.Top, work.Bottom - Height)));
        Show(owner);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape)
            return base.ProcessCmdKey(ref msg, keyData);
        Close();
        return true;
    }

    private void SelectPose(SculptPreviewPose target)
    {
        for (int i = 0; i < pose.Items.Count; i++)
            if (pose.Items[i] is PoseOption option && option.Pose == target)
            {
                pose.SelectedIndex = i;
                break;
            }
    }

    private void Changed()
    {
        if (!compare.Enabled && Selection != SculptAttachmentSection.None || Original && Selection == SculptAttachmentSection.None)
        {
            Original = false;
            compare.Text = "查看原稿";
        }
        SetPreviewReady(false);
        PreviewChanged?.Invoke();
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }
}
