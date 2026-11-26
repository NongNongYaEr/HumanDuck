namespace HumanDuck;

internal sealed class FaceTrackingInspector : UserControl
{
    private readonly CheckedListBox curves = new()
    {
        Name = "faceTrackingCurves", Dock = DockStyle.Fill, CheckOnClick = true,
        BackColor = StudioStyle.Raised, ForeColor = StudioStyle.Text, BorderStyle = BorderStyle.FixedSingle
    };
    private readonly Button undo = StudioStyle.Button("撤销"), redo = StudioStyle.Button("重做");
    private readonly Button apply = StudioStyle.Button("应用曲线修正", primary: true);
    private readonly Button automatic = StudioStyle.Button("自动曲线求解");
    private readonly Button undoSolve = StudioStyle.Button("撤销头部修正");
    private readonly Label solveStatus = StudioStyle.Label("", StudioStyle.Muted);
    private bool updating;
    internal event Action? ApplyRequested, AutomaticRequested, UndoSolveRequested;

    internal FaceTrackingInspector(ContourCanvas canvas)
    {
        Name = "faceTrackingInspector";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        var layout = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 5, Dock = DockStyle.Fill,
            BackColor = StudioStyle.Surface, Padding = new Padding(12, 8, 12, 6)
        };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.Controls.Add(StudioStyle.Heading("面部追踪", 12));
        var hint = StudioStyle.Label("拖动控制点调整曲线。Ctrl 点击新增，Alt 点击删除。", StudioStyle.Muted);
        hint.MaximumSize = new Size(325, 0);
        hint.Margin = new Padding(0, 3, 0, 8);
        layout.Controls.Add(hint);
        curves.Margin = new Padding(0, 0, 0, 8);
        for (int i = 0; i < canvas.Draft.Curves.Length; i++)
            curves.Items.Add(FaceTrackingLayout.Curves[i].Label, canvas.Draft.Curves[i].Visible);
        curves.ItemCheck += (_, e) =>
        {
            if (!updating)
                canvas.SetCurveVisible(canvas.Draft.Curves[e.Index], e.NewValue == CheckState.Checked);
        };
        layout.Controls.Add(curves);

        var controls = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty, BackColor = StudioStyle.Surface
        };
        var curveColor = StudioStyle.Button("曲线颜色");
        var pointColor = StudioStyle.Button("点位颜色");
        var size = new NumericUpDown
        {
            Name = "faceTrackingPointSize", Minimum = 2, Maximum = 18, Value = canvas.PointSize,
            Width = 60, BackColor = StudioStyle.Raised, ForeColor = StudioStyle.Text,
            Margin = new Padding(3, 8, 8, 2)
        };
        undo.Name = "faceTrackingUndo";
        redo.Name = "faceTrackingRedo";
        undo.Enabled = redo.Enabled = false;
        undo.Click += (_, _) => canvas.Undo();
        redo.Click += (_, _) => canvas.Redo();
        curveColor.Click += (_, _) => Choose(canvas.CurveColor, color => canvas.CurveColor = color);
        pointColor.Click += (_, _) => Choose(canvas.PointColor, color => canvas.PointColor = color);
        size.ValueChanged += (_, _) => canvas.PointSize = (int)size.Value;
        var label = StudioStyle.Label("点位大小", StudioStyle.Text);
        label.Margin = new Padding(3, 10, 0, 0);
        controls.Controls.AddRange([curveColor, pointColor, label, size, undo, redo]);
        layout.Controls.Add(controls);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty, BackColor = StudioStyle.Raised, Padding = new Padding(4)
        };
        apply.Name = "faceTrackingApplyCorrection";
        automatic.Name = "faceTrackingAutoSolve";
        undoSolve.Name = "faceTrackingUndoCorrection";
        solveStatus.Name = "faceTrackingSolveStatus";
        solveStatus.MaximumSize = new Size(330, 0);
        solveStatus.Margin = new Padding(4, 4, 4, 5);
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        automatic.Click += (_, _) => AutomaticRequested?.Invoke();
        undoSolve.Click += (_, _) => UndoSolveRequested?.Invoke();
        actions.Controls.AddRange([automatic, apply, undoSolve, solveStatus]);
        actions.SetFlowBreak(automatic, true);
        actions.SetFlowBreak(undoSolve, true);
        layout.Controls.Add(actions);
        Controls.Add(layout);

        canvas.Edited += () =>
        {
            if (IsDisposed)
                return;
            updating = true;
            for (int i = 0; i < canvas.Draft.Curves.Length; i++)
                curves.SetItemChecked(i, canvas.Draft.Curves[i].Visible);
            updating = false;
            undo.Enabled = canvas.Draft.CanUndo;
            redo.Enabled = canvas.Draft.CanRedo;
        };

        void Choose(Color current, Action<Color> set)
        {
            using var dialog = new ColorDialog { Color = current, FullOpen = true };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                set(dialog.Color);
        }
    }

    internal void ShowSolveState(bool canApply, bool canAutomatic, bool canUndo, string message)
    {
        apply.Enabled = canApply;
        automatic.Enabled = canAutomatic;
        undoSolve.Enabled = canUndo;
        solveStatus.Text = message;
    }
}
