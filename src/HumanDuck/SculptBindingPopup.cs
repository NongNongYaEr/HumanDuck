namespace HumanDuck;

internal enum SculptBindingChoice { Edit, Bind, Retry, SaveDraft, Undo }

internal sealed class SculptBindingPopup : Form
{
    internal SculptBindingChoice Choice { get; private set; }
    internal event Action<bool>? PreviewChanged;
    internal event Action? LocateRequested;

    internal SculptBindingPopup(string detail, float? fitMm, bool locate, bool retry, bool save, bool undo)
    {
        Name = "sculptBindingPopup";
        Text = "DNA 绑定矫正";
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new(466, 0);
        StudioStyle.Dialog(this);

        bool hasFit = fitMm.HasValue;
        var content = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(16)
        };
        AddLabel(detail, StudioStyle.Second);
        AddLabel(hasFit ? $"矫正最大移动 {fitMm:F3} mm，已通过绑定校验。可在视口对照后采用。" :
            "当前雕刻稿已保留，可继续修整后再生成。", StudioStyle.Text);

        var tools = Row();
        if (hasFit)
        {
            var preview = StudioStyle.Button("查看原稿");
            preview.Name = "sculptBindingPreviewToggle";
            bool corrected = true;
            preview.Click += (_, _) =>
            {
                corrected = !corrected;
                preview.Text = corrected ? "查看原稿" : "查看矫正";
                PreviewChanged?.Invoke(corrected);
            };
            tools.Controls.Add(preview);
        }
        if (locate)
        {
            var focus = StudioStyle.Button("定位问题");
            focus.Name = "sculptBindingLocate";
            focus.Click += (_, _) => LocateRequested?.Invoke();
            tools.Controls.Add(focus);
        }
        if (undo)
            tools.Controls.Add(ActionButton("撤销上次修改", "sculptBindingUndo", SculptBindingChoice.Undo));
        if (tools.Controls.Count > 0)
            content.Controls.Add(tools);

        var actions = Row();
        if (hasFit)
            actions.Controls.Add(ActionButton("采用矫正并生成", "sculptBindingAccept", SculptBindingChoice.Bind, primary: true));
        if (retry)
            actions.Controls.Add(ActionButton("尝试更大矫正（≤ 1 mm）", "sculptBindingRetry", SculptBindingChoice.Retry, primary: true));
        if (save)
            actions.Controls.Add(ActionButton("保存雕刻稿…", "sculptBindingSave", SculptBindingChoice.SaveDraft));
        actions.Controls.Add(ActionButton("继续雕刻", "sculptBindingBack", SculptBindingChoice.Edit, primary: !hasFit && !retry));
        content.Controls.Add(actions);
        Controls.Add(content);

        void AddLabel(string text, Color color)
        {
            var label = StudioStyle.Label(text, color);
            label.MaximumSize = new(430, 0);
            label.Margin = new Padding(0, 0, 0, 9);
            content.Controls.Add(label);
        }

        static FlowLayoutPanel Row() => new()
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty
        };
    }

    internal void Open(Form owner)
    {
        var work = Screen.FromControl(owner).WorkingArea;
        PerformLayout();
        var desired = new Point(owner.Left + 18, owner.Top + 104);
        Location = work.IntersectsWith(owner.Bounds)
            ? new Point(Math.Clamp(desired.X, work.Left, Math.Max(work.Left, work.Right - Width)),
                Math.Clamp(desired.Y, work.Top, Math.Max(work.Top, work.Bottom - Height)))
            : desired;
        Show(owner);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape)
            return base.ProcessCmdKey(ref msg, keyData);
        Close();
        return true;
    }

    private Button ActionButton(string label, string name, SculptBindingChoice choice, bool primary = false)
    {
        var button = StudioStyle.Button(label, primary);
        button.Name = name;
        button.Click += (_, _) =>
        {
            Choice = choice;
            Close();
        };
        return button;
    }
}
