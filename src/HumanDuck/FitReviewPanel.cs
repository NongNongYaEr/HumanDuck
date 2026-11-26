namespace HumanDuck;

internal enum FitCheckPose { Neutral, Blink, Jaw, Smile }

internal sealed record FitComparison(Scene Source, Scene Neutral, GlbFitStats Stats, GlbFitReview Regions,
    string SourceFile, string SourceName, FaceTrackingArchive? FaceTracking = null,
    NoseOcclusionFitOutcome NoseOcclusion = NoseOcclusionFitOutcome.None)
{
    internal string? OcclusionSummary => NoseOcclusion switch
    {
        NoseOcclusionFitOutcome.Refitted => "鼻区已按下层表面复拟合",
        NoseOcclusionFitOutcome.Retained => "鼻区疑似遮挡，保留首次拟合",
        _ => null
    };

    internal void DeleteSource() => DnaDocument.DeleteScratch(SourceFile);
}

internal sealed class FitReviewPanel : UserControl
{
    internal static readonly string[] AnchorNames = ["画面左眼外角", "画面左眼内角", "画面右眼内角", "画面右眼外角",
        "画面左嘴角", "画面右嘴角", "唇缝左侧辅助", "唇缝右侧辅助"];
    private readonly Label view = new() { AutoSize = true };
    private readonly Label summary = new() { AutoSize = true };
    private readonly Label regions = new() { AutoSize = true };
    private readonly Label guidance = new() { AutoSize = true };
    private readonly Label anchorHelp = new() { AutoSize = true, MaximumSize = new(300, 0) };
    private readonly Label anchorResults = new() { AutoSize = true, MaximumSize = new(300, 0) };
    private readonly ComboBox corner = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
    private readonly Button mark = new() { Text = "开始标记", AutoSize = true };
    private readonly Button remove = new() { Text = "删除所选", AutoSize = true };
    private readonly Button abort = new() { Text = "取消标记", AutoSize = true };
    private readonly Button refit = new() { Text = "局部重拟合", AutoSize = true };
    private readonly Button restore = new() { Text = "恢复初始拟合", AutoSize = true };
    private readonly Button after = new() { Text = "调整后", AutoSize = true };
    private readonly FlowLayoutPanel viewButtons;
    private readonly FlowLayoutPanel poseButtons;
    private readonly Control faceReview;
    private readonly Control bodyReview;
    private readonly TextBox stageTemplate = new() { Name = "fitBodyStageTemplate", Dock = DockStyle.Fill };
    private readonly Button solveBody = StudioStyle.Button("求解身体", primary: true);
    private readonly Button resetBody = StudioStyle.Button("重置身体");
    private readonly Button undoBody = StudioStyle.Button("撤销身体操作");
    private readonly Button showBodyResult = StudioStyle.Button("拟合结果");
    private readonly Button showBodySource = StudioStyle.Button("原始身体");
    private readonly Label stageStatus = StudioStyle.Label("", StudioStyle.Muted);
    private IReadOnlyDictionary<int, FitAnchor> anchors = new Dictionary<int, FitAnchor>();

    internal event Action<FitReviewView>? ViewRequested;
    internal event Action<FitCheckPose>? PoseRequested;
    internal event Action<int>? MarkRequested, RemoveRequested;
    internal event Action? AbortRequested, RefitRequested, RestoreRequested;
    internal event Action<bool>? BodyStageRequested, BodyStageCompareRequested;
    internal event Action? BodyStageUndoRequested, BodyStageTemplateChanged;

    internal FitReviewPanel()
    {
        Name = "fitReview";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        corner.Name = "fitAnchorPoint";
        mark.Name = "fitMarkAnchor";
        abort.Name = "fitAbortAnchor";
        refit.Name = "fitCorrectAnchors";
        restore.Name = "fitRestoreAnchors";
        StudioStyle.Input(corner);
        foreach (var button in new[] { mark, remove, abort, refit, restore, after })
            StudioStyle.StyleButton(button, primary: button == refit);
        view.ForeColor = StudioStyle.Accent;
        guidance.ForeColor = anchorHelp.ForeColor = StudioStyle.Muted;
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        Add(StudioStyle.Heading("拟合检查", 12));
        Add(view);
        viewButtons = Buttons(("原始 GLB", () => ViewRequested?.Invoke(FitReviewView.Source)),
            ("初始拟合", () => ViewRequested?.Invoke(FitReviewView.Baseline)));
        after.Click += (_, _) => ViewRequested?.Invoke(FitReviewView.Corrected);
        viewButtons.Controls.Add(after);
        Add(viewButtons);
        Add(summary);
        Add(regions);
        Add(StudioStyle.Heading("表情检查", 11));
        poseButtons = Buttons(("中性", () => PoseRequested?.Invoke(FitCheckPose.Neutral)),
            ("闭眼", () => PoseRequested?.Invoke(FitCheckPose.Blink)),
            ("张嘴", () => PoseRequested?.Invoke(FitCheckPose.Jaw)),
            ("左侧微笑", () => PoseRequested?.Invoke(FitCheckPose.Smile)));
        Add(poseButtons);
        Add(guidance);
        Add(StudioStyle.Heading("手动锚点", 11));
        corner.Items.AddRange(AnchorNames);
        corner.SelectedIndex = 0;
        corner.SelectedIndexChanged += (_, _) => remove.Enabled = anchors.ContainsKey(corner.SelectedIndex);
        mark.Click += (_, _) => MarkRequested?.Invoke(corner.SelectedIndex);
        remove.Click += (_, _) => RemoveRequested?.Invoke(corner.SelectedIndex);
        abort.Click += (_, _) => AbortRequested?.Invoke();
        refit.Click += (_, _) => RefitRequested?.Invoke();
        restore.Click += (_, _) => RestoreRequested?.Invoke();
        Add(Row(corner, mark, remove, abort));
        Add(anchorHelp);
        Add(Row(refit, restore));
        Add(anchorResults);
        faceReview = layout;
        Controls.Add(layout);
        bodyReview = BuildBodyStage();
        Controls.Add(bodyReview);

        void Add(Control control)
        {
            control.Margin = new Padding(0, 0, 0, 8);
            int row = layout.RowCount++;
            layout.RowStyles.Add(new(SizeType.AutoSize));
            layout.Controls.Add(control, 0, row);
        }

        static FlowLayoutPanel Buttons(params (string Text, Action Click)[] actions)
        {
            var row = Row();
            foreach (var (text, click) in actions)
            {
                var button = StudioStyle.Button(text);
                button.Click += (_, _) => click();
                row.Controls.Add(button);
            }
            return row;
        }

        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill };
            row.Controls.AddRange(controls);
            return row;
        }
    }

    internal string BodyStageTemplate
    {
        get => stageTemplate.Text.Trim();
        set => stageTemplate.Text = value;
    }

    internal void ShowBodyStage(bool open)
    {
        faceReview.Visible = !open;
        bodyReview.Visible = open;
    }

    internal void SetBodyStageState(bool canRun, bool canUndo, bool whole, bool original, string sourceLabel, string message)
    {
        solveBody.Enabled = resetBody.Enabled = canRun;
        undoBody.Enabled = canUndo;
        showBodyResult.Enabled = !whole || original;
        showBodySource.Enabled = !original;
        showBodySource.Text = sourceLabel;
        stageStatus.Text = message;
    }

    private Control BuildBodyStage()
    {
        var layout = new TableLayoutPanel
        {
            Name = "fitBodyStagePage", Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true,
            Padding = new Padding(12), Visible = false
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var choose = StudioStyle.Button("浏览…");
        choose.Name = "fitBodyStageBrowseTemplate";
        choose.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Filter = "MetaHuman DNA (*.dna)|*.dna", CheckFileExists = true,
                Title = "选择本机身体模板 DNA" };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                BodyStageTemplate = dialog.FileName;
        };
        StudioStyle.Input(stageTemplate);
        stageTemplate.TextChanged += (_, _) => BodyStageTemplateChanged?.Invoke();
        solveBody.Name = "fitSolveBody";
        resetBody.Name = "fitResetBody";
        undoBody.Name = "fitUndoBodyStage";
        showBodyResult.Name = "fitBodyStageResult";
        showBodySource.Name = "fitBodyStageSource";
        stageStatus.Name = "fitBodyStageStatus";
        stageStatus.MaximumSize = new Size(290, 0);
        solveBody.Click += (_, _) => BodyStageRequested?.Invoke(false);
        resetBody.Click += (_, _) => BodyStageRequested?.Invoke(true);
        undoBody.Click += (_, _) => BodyStageUndoRequested?.Invoke();
        showBodyResult.Click += (_, _) => BodyStageCompareRequested?.Invoke(false);
        showBodySource.Click += (_, _) => BodyStageCompareRequested?.Invoke(true);
        Add(StudioStyle.Heading("手动身体", 12));
        Add(StudioStyle.Label("保留当前头部和领口。体型变化时，脚底高度可随身体变化。", StudioStyle.Muted));
        Add(StudioStyle.Heading("本机身体模板 DNA", 10));
        var files = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        files.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        files.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        files.Controls.Add(stageTemplate, 0, 0);
        files.Controls.Add(choose, 1, 0);
        Add(files);
        Add(StudioStyle.Label("求解使用已保存的源 GLB。重置恢复所选模板的默认身体比例。", StudioStyle.Muted));
        Add(Row(solveBody, resetBody));
        Add(Row(showBodyResult, showBodySource));
        Add(Row(undoBody));
        Add(stageStatus);
        return layout;

        void Add(Control control)
        {
            control.Margin = new Padding(0, 0, 0, 8);
            if (control is Label label)
                label.MaximumSize = new Size(290, 0);
            int row = layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control, 0, row);
        }

        static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            row.Controls.AddRange(controls);
            return row;
        }
    }

    internal void Bind(FitComparison comparison)
    {
        ShowView(FitReviewView.Baseline);
        ShowGuidance(FitCheckPose.Neutral);
        string distance = comparison.FaceTracking?.CreatorCustomHead == true
            ? $"MetaHuman Creator 头部还原\n初始表面对齐　{comparison.Stats.BeforeRmsMm:0.0} → {comparison.Stats.AfterRmsMm:0.0} mm"
            : $"整体表面距离　{comparison.Stats.BeforeRmsMm:0.0} → {comparison.Stats.AfterRmsMm:0.0} mm";
        summary.Text = comparison.OcclusionSummary is { } occlusion ? $"{distance}\n{occlusion}" : distance;
        regions.Text = "初始拟合 · 匹配率和已匹配表面的均方根距离\n" +
            $"眼睑　{Measure(comparison.Regions.Eyelids)}\n鼻部　{Measure(comparison.Regions.Nose)}\n唇部　{Measure(comparison.Regions.Lips)}";
    }

    private static string Measure(FitRegion region)
    {
        if (region.Samples == 0)
            return "模板缺少对应区域";
        if (region.Matched == 0)
            return "0% · 无有效表面对应";
        return $"{region.Matched / (float)region.Samples:P0} · {region.RmsMm:0.0} mm";
    }

    internal void ShowView(FitReviewView current) => view.Text = current switch
    {
        FitReviewView.Source => "当前画面　原始 GLB（已对齐）",
        FitReviewView.Corrected => "当前画面　调整后",
        _ => "当前画面　初始拟合"
    };

    internal void ShowAnchors(IReadOnlyDictionary<int, FitAnchor> points, bool marking, bool corrected,
        string instruction, string results, bool canRefit)
    {
        anchors = points;
        corner.Enabled = mark.Enabled = !marking && canRefit;
        remove.Enabled = !marking && canRefit && points.ContainsKey(corner.SelectedIndex);
        abort.Visible = marking;
        viewButtons.Enabled = poseButtons.Enabled = !marking;
        after.Enabled = corrected;
        refit.Enabled = !marking && canRefit && points.Count > 0;
        restore.Enabled = !marking && corrected;
        anchorHelp.Text = instruction;
        anchorResults.Text = results;
    }

    internal void ShowGuidance(FitCheckPose pose) => guidance.Text = pose switch
    {
        FitCheckPose.Blink => "看上下眼睑是否合拢，是否穿进眼球。",
        FitCheckPose.Jaw => "看唇缘、牙齿和舌头，检查是否穿帮。",
        FitCheckPose.Smile => "看左嘴角是否拉起，右侧是否保持自然。",
        _ => "同机位切换原头和拟合头，比较眼角、鼻翼和唇缝。"
    };
}
