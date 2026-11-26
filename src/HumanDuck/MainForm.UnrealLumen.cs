namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripMenuItem viewportUnrealLumen = new("UE Lumen 静帧") { Name = "viewportUnrealLumen", Enabled = false };
    private readonly ToolStripMenuItem viewportAutoUnrealLumen = new("打开整人时自动开启实时 Lumen")
        { Name = "viewportAutoUnrealLumen", CheckOnClick = true };
    private readonly ToolStripButton viewportLumenAction = new("UE Lumen 静帧")
        { Name = "viewportLumenAction", Available = false };
    private readonly string autoLumenPreferencePath;
    private bool autoLumenEnabled, automaticLumenDispatchQueued;
    private (DnaDocument Head, WholeCharacter Character)? automaticLumenRequest;
    private (Camera Camera, ViewportLight Lighting, Size Resolution)? shownLumenFrame;
    private Panel? lumenPreviewView;
    private PictureBox? lumenPreviewImage;
    private string? lumenPreviewEditor;
    internal UnrealLumenRenderInfo? LastLumenRender { get; private set; }
    internal bool? AutoLumenPreviewOverride { get; set; }
    internal Task? LumenPreviewTask { get; private set; }

    private bool CanPreviewUnrealLumen => CanImport && markingAnchor is null && wholeCharacter is not null &&
        dna is not null && !showOriginalCharacter && faceTrackingCanvas is null && !uploading;
    private bool AutomaticLumenEnabled => RequireUnrealViewport || (AutoLumenPreviewOverride ?? autoLumenEnabled);
    private (Camera Camera, ViewportLight Lighting, Size Resolution) LumenFrame => (camera, ViewportLightForDocument, ViewSize);

    private void WireLumenPreviewMenu()
    {
        viewportUnrealLumen.ToolTipText = "使用本机 UE 离屏渲染已应用的整人、当前机位和灯光";
        viewportUnrealLumen.Click += (_, _) =>
        {
            if (!CanPreviewUnrealLumen || liveUnrealCancellation is not null)
                return;
            if (SelectLumenPreviewEditor() is { } editor)
                _ = PreviewUnrealLumenAsync(editor);
        };
        viewportAutoUnrealLumen.ToolTipText = "打开已装配头身的人物后自动启动本机 UE 实时视口。";
        viewportAutoUnrealLumen.Click += (_, _) => SetAutomaticLumenPreview(viewportAutoUnrealLumen.Checked);
        viewportLumenAction.Click += (_, _) => viewportUnrealLumen.PerformClick();
        viewportEnvironment.DropDownOpening += (_, _) => UpdateLumenPreviewCommand();
        viewportEnvironment.DropDownItems.AddRange([new ToolStripSeparator(), viewportUnrealLumen, viewportAutoUnrealLumen]);
        WireLiveUnrealPreview();
        UpdateLumenPreviewCommand();
    }

    private string? SelectLumenPreviewEditor()
    {
        if (FindLumenPreviewEditor() is { } editor)
            return editor;
        using var dialog = new OpenFileDialog
        {
            Title = "选择用于 Lumen 预览的 UnrealEditor-Cmd.exe",
            Filter = "UE 命令行编辑器 (UnrealEditor-Cmd.exe)|UnrealEditor-Cmd.exe",
            FileName = "UnrealEditor-Cmd.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return null;
        if (UnrealLumenPreview.MatchesReceiver(dialog.FileName))
            lumenPreviewEditor = dialog.FileName;
        return dialog.FileName;
    }

    private string? FindLumenPreviewEditor() => UnrealLumenPreview.FindEditor(lumenPreviewEditor ?? unrealTarget?.Editor ??
        UnrealCharacterTransfer.ReadTarget()?.Editor);

    private void UpdateLumenPreviewCommand()
    {
        viewportUnrealLumen.Enabled = CanPreviewUnrealLumen && liveUnrealCancellation is null && !EmbeddedLumenVisible;
        viewportAutoUnrealLumen.Checked = AutomaticLumenEnabled;
        viewportLumenAction.Available = !RequireUnrealViewport && !closing && wholeCharacter is not null && dna is not null &&
            lumenPreviewView is null && liveUnrealCancellation is null && !EmbeddedLumenVisible;
        viewportLumenAction.AccessibleName = "用当前机位手动生成一张 UE Lumen 静帧";
        viewportLumenAction.ToolTipText = viewportLumenAction.AccessibleName;
        viewportLumenAction.Enabled = viewportUnrealLumen.Enabled;
        UpdateLiveUnrealCommand();
    }

    private void SetAutomaticLumenPreview(bool enabled)
    {
        if (RequireUnrealViewport)
            return;
        try
        {
            if (AutoLumenPreviewOverride.HasValue)
                AutoLumenPreviewOverride = enabled;
            else
            {
                if (!enabled)
                    File.Delete(autoLumenPreferencePath);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(autoLumenPreferencePath)!);
                    File.WriteAllText(autoLumenPreferencePath, "enabled\n");
                }
                autoLumenEnabled = enabled;
            }
            if (enabled)
                RequestAutomaticLumenPreview();
            else
            {
                InterruptAutomaticLumenPreview();
                StopLiveUnrealPreview(refresh: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = "无法保存自动 Lumen 预览设置";
        }
        UpdateLumenPreviewCommand();
    }

    private void RequestAutomaticLumenPreview()
    {
        automaticLumenRequest = AutomaticLumenEnabled && !closing && showWholeCharacter && !showOriginalCharacter &&
            dna is { } head && wholeCharacter is { } character ? (head, character) : null;
        StartRequestedLumenPreview();
    }

    private void StartRequestedLumenPreview()
    {
        if (embeddedWorkspace?.SceneOnly == true || EmbeddedCharacterMatches || EmbeddedCanShowRawScene)
        {
            automaticLumenRequest = null;
            RefreshEmbeddedWorkspace();
            return;
        }
        if (automaticLumenRequest is null || automaticLumenDispatchQueued || busy || uploading || closing ||
            liveUnrealCancellation is { IsCancellationRequested: true })
            return;
        if (liveUnrealCancellation is not null)
        {
            automaticLumenRequest = null;
            return;
        }
        if (!CanStartLiveUnreal)
            return;
        automaticLumenDispatchQueued = true;
        _ = StartAutomaticLumenPreviewAsync();
    }

    private async Task StartAutomaticLumenPreviewAsync()
    {
        await Task.Yield();
        automaticLumenDispatchQueued = false;
        if (automaticLumenRequest is not { } request || !CanStartLiveUnreal)
            return;
        automaticLumenRequest = null;
        if (!AutomaticLumenEnabled || !showWholeCharacter || !ReferenceEquals(dna, request.Head) ||
            !ReferenceEquals(wholeCharacter, request.Character))
            return;
        if (FindLumenPreviewEditor() is not { } editor)
        {
            status.Text = RequireUnrealViewport ? "未找到匹配的本机 UE，无法打开 Lumen 视口。" :
                "未找到匹配的本机 UE";
            SetUnrealViewportNotice(status.Text);
            return;
        }
        _ = PreviewLiveUnrealAsync(editor, automatic: true);
    }

    private void InterruptAutomaticLumenPreview() => automaticLumenRequest = null;

    private void CheckLumenFraming()
    {
        if (shownLumenFrame is { } shown && shown != LumenFrame)
            CloseLumenPreview();
    }

    internal Task PreviewUnrealLumenAsync(string? editor = null) =>
        CanPreviewUnrealLumen && liveUnrealCancellation is null &&
            dna is { } head && wholeCharacter is { } character
            ? operationTask = LumenPreviewTask = RenderUnrealLumenAsync(editor ?? FindLumenPreviewEditor(), head, character)
            : Task.CompletedTask;

    private async Task RenderUnrealLumenAsync(string? editor, DnaDocument head, WholeCharacter character)
    {
        using var current = new CancellationTokenSource();
        var frame = LumenFrame;
        string name = displayedName ?? "HumanDuckCharacter";
        bool nativeFacialGrooms = useNativeFacialGrooms;
        BeginOperation(current, "准备 UE Lumen 静帧");
        LastLumenRender = null;
        try
        {
            if (editor is null)
                throw new FileNotFoundException("未找到本机 UE。请从视口的灯光菜单选择用于 Lumen 预览的 UnrealEditor-Cmd.exe。");
            var scene = UnrealLumenScene.Create(frame.Camera, frame.Lighting, frame.Resolution);
            var progressSink = new Progress<ImportProgress>(value => UpdateCharacterProgress(current, value));
            var (image, report) = await UnrealLumenPreview.RenderAsync(editor, scene, head, character, name, nativeFacialGrooms,
                CreateFitScratch, progressSink, current.Token);
            if (closing || viewportFailed || current.IsCancellationRequested)
            {
                image.Dispose();
                current.Token.ThrowIfCancellationRequested();
                return;
            }
            shownLumenFrame = frame;
            ShowLumenPreview(image, report);
            status.Text = "UE Lumen 预览已完成 · 返回编辑可继续调整";
        }
        catch (OperationCanceledException)
        {
            if (!closing)
                status.Text = "已取消 UE Lumen 预览";
        }
        catch (Exception error)
        {
            if (!closing && !current.IsCancellationRequested)
            {
                status.Text = "UE Lumen 预览失败";
                ShowError(error.Message, "UE Lumen 预览", error);
            }
        }
        finally
        {
            EndOperation();
        }
    }

    private void ShowLumenPreview(Bitmap image, UnrealLumenRenderInfo report)
    {
        var view = new Panel { Name = "viewportLumenPreview", BackColor = StudioStyle.Surface };
        var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = LogicalToDeviceUnits(39),
            ColumnCount = 2, BackColor = StudioStyle.Raised, Padding = new Padding(8, 3, 6, 3) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var caption = StudioStyle.Label($"UE Lumen · {report.Width} × {report.Height} · LOD {report.CharacterLods!["Face"]} · 中性姿势 · {report.ElapsedSeconds:0} 秒",
            StudioStyle.Text);
        caption.Name = "viewportLumenCaption";
        caption.Dock = DockStyle.Fill;
        caption.TextAlign = ContentAlignment.MiddleLeft;
        caption.AutoSize = false;
        caption.AutoEllipsis = true;
        if (report.Warnings is { Length: > 0 } warnings)
        {
            caption.Text += " · " + warnings[0];
            caption.AccessibleDescription = string.Join(Environment.NewLine, warnings);
        }
        var back = StudioStyle.Button("返回编辑");
        back.Name = "viewportLumenReturn";
        back.Click += (_, _) => CloseLumenPreview();
        header.Controls.Add(caption, 0, 0);
        header.Controls.Add(back, 1, 0);
        var picture = new PictureBox { Name = "viewportLumenImage", Dock = DockStyle.Fill,
            AccessibleName = "UE Lumen 预览图", SizeMode = PictureBoxSizeMode.Zoom, Image = image };
        view.Controls.Add(picture);
        view.Controls.Add(header);
        lumenPreviewView = view;
        lumenPreviewImage = picture;
        LastLumenRender = report;
        viewportLayout.SetLumenPreviewView(view);
        UpdateLumenPreviewCommand();
    }

    private void CloseLumenPreview()
    {
        if (lumenPreviewView is not { } view)
            return;
        var image = lumenPreviewImage?.Image;
        lumenPreviewImage = null;
        lumenPreviewView = null;
        shownLumenFrame = null;
        viewportLayout.SetLumenPreviewView(null);
        image?.Dispose();
        view.Dispose();
        UpdateLumenPreviewCommand();
    }
}
