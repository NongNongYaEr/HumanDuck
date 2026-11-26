namespace HumanDuck;

internal sealed class HeadRestoreReviewPanel : UserControl
{
    private readonly Button compare = StudioStyle.Button("按住看原头");
    private readonly Button adjust = StudioStyle.Button("局部校正…");
    private readonly Button reset = StudioStyle.Button("重置局部校正");
    private readonly Button apply = StudioStyle.Button("应用还原", primary: true);
    private readonly Label instruction = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label view = StudioStyle.Heading("还原结果", 12);
    private bool holding;
    internal event Action<bool>? Compare, Finish;
    internal event Action? Adjust, Reset;
    internal event Action<CameraView>? Angle;

    internal HeadRestoreReviewPanel(string name, string summary)
    {
        Name = "restoreHeadReview";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new(12) };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.Controls.Add(StudioStyle.Heading(name, 11));
        var details = StudioStyle.Label(summary, StudioStyle.Muted);
        details.MaximumSize = instruction.MaximumSize = new(300, 0);
        details.Margin = new(0, 4, 0, 12);
        layout.Controls.Add(details);
        layout.Controls.Add(view);
        compare.Name = "restoreCompareSource";
        compare.Dock = DockStyle.Fill;
        compare.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) Hold(true); };
        compare.MouseUp += (_, _) => Hold(false);
        compare.MouseCaptureChanged += (_, _) => { if (!compare.Capture) Hold(false); };
        compare.KeyDown += (_, e) => { if (e.KeyCode == Keys.Space) { e.Handled = true; Hold(true); } };
        compare.KeyUp += (_, e) => { if (e.KeyCode == Keys.Space) { e.Handled = true; Hold(false); } };
        compare.LostFocus += (_, _) => Hold(false);
        compare.EnabledChanged += (_, _) => { if (!compare.Enabled) Hold(false); };
        layout.Controls.Add(compare);
        var angles = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new(0, 2, 0, 8) };
        foreach (var (label, direction) in new[] { ("正面", CameraView.Front), ("左侧", CameraView.Left), ("右侧", CameraView.Right) })
        {
            var button = StudioStyle.Button(label);
            button.Name = $"restoreView{direction}";
            button.Click += (_, _) => Angle?.Invoke(direction);
            angles.Controls.Add(button);
        }
        layout.Controls.Add(angles);
        adjust.Name = "restoreAdjustPoint";
        adjust.Click += (_, _) => Adjust?.Invoke();
        reset.Name = "restoreResetPoints";
        reset.Visible = false;
        reset.Click += (_, _) => Reset?.Invoke();
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        row.Controls.AddRange([adjust, reset]);
        layout.Controls.Add(row);
        layout.Controls.Add(instruction);
        var cancel = StudioStyle.Button("放弃");
        cancel.Name = "restoreDiscard";
        cancel.Click += (_, _) => Finish?.Invoke(false);
        apply.Name = "restoreApply";
        apply.Click += (_, _) => Finish?.Invoke(true);
        var footer = StudioStyle.CommitRow(apply, cancel);
        footer.Dock = DockStyle.Bottom;
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(layout);
        Controls.Add(scroll);
        Controls.Add(footer);
        SetPicking(false);
    }

    internal void ShowSource(bool original) => view.Text = original ? "原始头模" : "还原结果";
    internal void SetInstruction(string message) => instruction.Text = message;
    internal void SetPicking(bool active)
    {
        compare.Enabled = apply.Enabled = reset.Enabled = !active;
        adjust.Text = active ? "取消选点" : "局部校正…";
        SetInstruction(active ? "先在还原头的皮肤上点一下需要校正的位置。" : "拖动旋转，滚轮缩放。可在眼睑、鼻尖或嘴角选点校正。");
    }
    internal void ShowReset(bool available) => reset.Visible = available;

    private void Hold(bool on)
    {
        if (holding == on) return;
        holding = on;
        Compare?.Invoke(on);
    }
}
