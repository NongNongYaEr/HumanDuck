namespace HumanDuck;

internal enum GeometryExportScope { Head, Body, Whole }

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem exportGeometry = new("导出静态网格 GLB…")
    {
        ToolTipText = "导出拟合后的几何、UV 和顶点色。可选中性或当前姿势。"
    };

    private void SelectGeometryExport()
    {
        using var options = new Form { Text = "导出静态网格 GLB", ClientSize = new Size(356, 235),
            FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false };
        StudioStyle.Dialog(options);
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(16) };
        var scope = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
        scope.Items.Add("头部");
        if (wholeCharacter is not null)
            scope.Items.AddRange(["身体", "整人"]);
        scope.SelectedIndex = showWholeCharacter && wholeCharacter is not null ? 2 : 0;
        var pose = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
        pose.Items.AddRange(["中性姿势", "当前表情与身体姿势"]);
        pose.SelectedIndex = 0;
        foreach (var (label, control) in new[] { ("导出范围", scope), ("导出姿势", pose) })
        {
            content.Controls.Add(StudioStyle.Label(label, StudioStyle.Text));
            StudioStyle.Input(control);
            control.Margin = new Padding(0, 4, 0, 10);
            content.Controls.Add(control);
        }
        var note = StudioStyle.Label("GLB 包含网格、UV 和顶点色。骨骼、表情绑定\n和外观素材随 DNA 与 UE 角色包交接。", StudioStyle.Muted);
        note.Margin = new Padding(0, 3, 0, 10);
        content.Controls.Add(note);
        var confirm = StudioStyle.Button("选择保存位置", primary: true);
        confirm.DialogResult = DialogResult.OK;
        var dismiss = StudioStyle.Button("取消");
        dismiss.DialogResult = DialogResult.Cancel;
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.AddRange([confirm, dismiss]);
        content.Controls.Add(actions);
        options.Controls.Add(content);
        options.AcceptButton = confirm;
        options.CancelButton = dismiss;
        if (options.ShowDialog(this) != DialogResult.OK)
            return;
        ChooseGeometryDestination((GeometryExportScope)scope.SelectedIndex, pose.SelectedIndex == 1);
    }

    private void ChooseGeometryDestination(GeometryExportScope scope, bool currentPose)
    {
        string part = scope switch { GeometryExportScope.Whole => "整人", GeometryExportScope.Body => "身体", _ => "头部" };
        using var destination = new SaveFileDialog { Filter = "glTF 2.0 二进制网格 (*.glb)|*.glb",
            DefaultExt = "glb", AddExtension = true, FileName = $"{displayedName ?? "人物"}-{part}.glb" };
        if (destination.ShowDialog(this) == DialogResult.OK)
            _ = SaveGeometryAsync(destination.FileName, scope, currentPose);
    }

    internal Task SaveGeometryAsync(string path, GeometryExportScope scope, bool currentPose = false) =>
        CanImport && markingAnchor is null && dna is { } head
            ? operationTask = ExportGeometryAsync(head, wholeCharacter, path, scope, currentPose) : Task.CompletedTask;

    private async Task ExportGeometryAsync(DnaDocument head, WholeCharacter? character, string path,
        GeometryExportScope scope, bool currentPose)
    {
        using var current = new CancellationTokenSource();
        BeginOperation(current, "准备导出网格", keepLiveUnreal: true);
        try
        {
            if (!Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("请选择扩展名为 .glb 的导出文件。");
            if (head.IsInputPath(path) || character?.Body.IsInputPath(path) == true)
                throw new IOException("请选择新的 GLB 文件名，原始输入文件会保留。");
            if (poseTask is { } posing)
                await posing;
            var controls = currentPose ? dnaControls.Snapshot() : head.NeutralControls();
            var pose = currentPose ? bodyPosePanel.Pose : default;
            var report = new Progress<ImportProgress>(value =>
            {
                if (cancellation != current || closing || value.Percent <= progress.Value)
                    return;
                progress.Value = value.Percent;
                status.Text = value.Stage;
            });
            await Task.Run(() =>
            {
                current.Token.ThrowIfCancellationRequested();
                var evaluated = EvaluateGeometry(head, character, controls, pose, scope, current.Token);
                var geometry = MouthRendering.Apply(WardrobeRendering.Apply(evaluated), head.Appearance);
                GlbWriter.Write(geometry, path, current.Token, report);
            }, current.Token);
            status.Text = $"已导出静态网格 · {Path.GetFileName(path)}";
        }
        catch (OperationCanceledException) { status.Text = "已取消导出网格"; }
        catch (Exception error)
        {
            status.Text = "导出静态网格失败";
            if (!closing)
                ShowError(error.Message, "导出静态网格 GLB", error);
        }
        finally { EndOperation(); }
    }

    private static Scene EvaluateGeometry(DnaDocument head, WholeCharacter? character, float[] controls,
        BodyPose pose, GeometryExportScope scope, CancellationToken token)
    {
        if (scope == GeometryExportScope.Head && (character is null || pose == default))
            return head.WithSurfaceLayout(head.EvaluateWardrobe(controls, head.WardrobeAppearance, token));
        if (character is null)
            throw new InvalidOperationException("请先拟合整人或加载身体 DNA。");
        if (scope is not (GeometryExportScope.Head or GeometryExportScope.Body or GeometryExportScope.Whole))
            throw new ArgumentOutOfRangeException(nameof(scope));
        var (face, body) = character.EvaluateWardrobePose(head, controls, pose, head.WardrobeAppearance, token);
        if (scope == GeometryExportScope.Head)
            return head.WithSurfaceLayout(face);
        body = character.Body.WithSurfaceLayout(body);
        return scope == GeometryExportScope.Body ? body : WholeCharacter.Assemble(head.WithSurfaceLayout(face), body);
    }
}
