namespace HumanDuck;

internal enum CharacterImportKind { FittedHead, FittedWhole, FittedParts, FittedBodyOnly, HeadDna, DnaPair, DnaMeshFit, DnaBodyFit, TemplateMesh, FitProject, UnrealIdentity, RestoreHead }

internal sealed record CharacterImportRequest(CharacterImportKind Kind, string Source, string? HeadTemplate = null,
    string? Body = null, string? Binding = null, string? Editor = null, string? BodyTemplate = null, string? AttachmentHead = null,
    IdentityFitOptions IdentityOptions = default, string? BodyMesh = null, bool RestoreBaseColor = true,
    bool PreserveHeadSize = false, bool RematchBody = false);

internal sealed partial class CharacterImportPanel : UserControl
{
    private readonly StudioModeTile meshMode = new("从自定义网格", "GLB 网格", StudioIcon.Body) { Checked = true };
    private readonly StudioModeTile restoreMode = new("从头模自动还原", "MetaHuman Creator 求解", StudioIcon.Portrait) { Name = "importRestoreMode" };
    private readonly TableLayoutPanel restoreInputs = Rows();
    private readonly CheckBox restoreColor = FitOption("restoreBaseColor", "还原原头基础色贴图", true);
    private readonly CheckBox rematchBody = FitOption("rematchBody", "用默认身体重新配身并另存副本", false);
    private readonly CheckBox preserveHeadSize = FitOption("preserveHeadSize", "配身时保留头部大小", false);
    private readonly TextBox restoreMesh = FileBox("restoreHeadMesh"), restoreTemplate = FileBox("restoreHeadTemplate"),
        restoreEditor = FileBox("restoreHeadEditor");
    private readonly Label restoreEnvironment = StudioStyle.Label("", StudioStyle.Muted);
    private readonly StudioModeTile templateMode = new("从同拓扑模板", "OBJ 与 DNA", StudioIcon.Layers);
    private readonly StudioModeTile projectMode = new("从拟合工程", "本地 .hduck", StudioIcon.Library);
    private readonly StudioModeTile identityMode = new("从 UE Identity", "Identity 资产", StudioIcon.Portrait);
    private readonly StudioModeTile dnaMode = new("从 DNA", "头部或整人绑定", StudioIcon.Blend);
    private readonly RadioButton dnaReplace = StudioStyle.Choice("直接应用绑定", true);
    private readonly RadioButton dnaMeshFit = StudioStyle.Choice("拟合头部网格", false);
    private readonly RadioButton dnaBodyFit = StudioStyle.Choice("拟合身体比例", false);
    private readonly RadioButton whole = StudioStyle.Choice("整身网格", false), parts = StudioStyle.Choice("头部与身体", true);
    private readonly TextBox mesh = FileBox("importMeshPath"), headMesh = FileBox("importHeadMeshPath"),
        bodyMesh = FileBox("importBodyMeshPath"), headTemplate = FileBox("importHeadTemplate"),
        bodyTemplate = FileBox("importBodyTemplate"), head = FileBox("importHeadDna"), body = FileBox("importBodyDna"),
        dnaDonor = FileBox("importDnaMeshDonor"), dnaBodyDonor = FileBox("importDnaBodyDonor"),
        dnaBodyHead = FileBox("importDnaBodyHead");
    private readonly TextBox templateMesh = FileBox("importTemplateMesh"), templateBinding = FileBox("importTemplateBinding"),
        templateDonor = FileBox("importTemplateDonor"), project = FileBox("importFitProjectPath");
    private readonly TextBox identity = FileBox("importIdentityAsset"), identityEditor = FileBox("importIdentityEditor"),
        identityBody = FileBox("importIdentityBodyDna"), identityDonor = FileBox("importIdentityHeadDonor");
    private readonly CheckBox identityEyes = FitOption("importIdentityEyes", "使用解算眼球网格", true),
        identityTeeth = FitOption("importIdentityTeeth", "使用解算牙齿网格", true),
        identityMetric = FitOption("importIdentityMetricScale", "保留 Identity 原始厘米尺度", false);
    private readonly TableLayoutPanel identityOptions = Rows();
    private readonly TableLayoutPanel meshInputs = Rows(), dnaInputs = Rows(), templateInputs = Rows(), projectInputs = Rows();
    private readonly TableLayoutPanel identityInputs = Rows();
    private readonly Control wholeMeshRow, headMeshRow, bodyMeshRow, bodyTemplateRow,
        dnaHeadRow, dnaDonorRow, dnaBodyDonorRow, dnaBodyHeadRow;
    private readonly Button apply = StudioStyle.Button("自动拟合", primary: true);
    private readonly Button openBodyStage = StudioStyle.Button("手动身体");
    private readonly Button inspectFit = StudioStyle.Button("手动点位");
    private readonly Button traceFace = StudioStyle.Button("追踪面部特征");
    private readonly Button openFaceTracking = StudioStyle.Button("2D 视图");
    private readonly Button closeInspection = StudioStyle.Button("返回导入输入");
    private readonly Panel filePage = new() { Dock = DockStyle.Fill };
    private readonly Panel inspectionPage = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Panel inspectionHost = new() { Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel comparison = new() { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 1, 0, 5) };
    private readonly FlowLayoutPanel trackingActions = new() { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
    private readonly RadioButton compareFitted = StudioStyle.Choice("拟合结果", true), compareSource = StudioStyle.Choice("原始整身", false);
    private readonly Label hint = StudioStyle.Label("", StudioStyle.Muted);
    private bool hasBoundHead, hasWholeComparison, hasFitInspection, hasFaceTracking;
    private string? suggestedHeadTemplate;
    internal event Action<CharacterImportRequest>? ApplyRequested;
    internal event Action? BodyStageRequested;
    internal event Action<bool>? CompareRequested;
    internal event Action? InspectFitRequested, CloseInspectionRequested;
    internal event Action? TraceFaceRequested, OpenFaceTrackingRequested;

    internal CharacterImportPanel()
    {
        Name = "characterImportPage";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var layout = Rows();
        layout.Padding = new Padding(12, 5, 12, 12);
        var modes = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 12) };
        modes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        modes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        meshMode.Name = "importMeshMode";
        templateMode.Name = "importTemplateMode";
        projectMode.Name = "importFitProjectMode";
        identityMode.Name = "importIdentityMode";
        dnaMode.Name = "importDnaMode";
        var choices = new[] { meshMode, restoreMode, templateMode, identityMode, dnaMode, projectMode };
        for (int i = 0; i < choices.Length; i++)
        {
            choices[i].Dock = DockStyle.Fill;
            choices[i].MinimumSize = new Size(0, LogicalToDeviceUnits(52));
            choices[i].Margin = new Padding(0, 0, 5, 5);
            modes.Controls.Add(choices[i], i % 2, i / 2);
        }
        layout.Controls.Add(modes);
        restoreInputs.Controls.Add(new StudioFileField("参考头模 · 中性 GLB", restoreMesh, ".glb"));
        restoreInputs.Controls.Add(new StudioFileField("表情绑定模板 · DNA", restoreTemplate, ".dna"));
        restoreInputs.Controls.Add(new StudioFileField("本机 UE 命令行编辑器", restoreEditor, ".exe", "UnrealEditor-Cmd.exe"));
        restoreEnvironment.Name = "restoreHeadEnvironment";
        restoreEnvironment.MaximumSize = new Size(310, 0);
        restoreInputs.Controls.Add(restoreEnvironment);
        restoreInputs.Controls.Add(restoreColor);
        layout.Controls.Add(restoreInputs);
        openBodyStage.Name = "importOpenBodyStage";
        openBodyStage.Visible = false;
        openBodyStage.Click += (_, _) => BodyStageRequested?.Invoke();
        meshMode.CheckedChanged += (_, _) => openBodyStage.Visible = meshMode.Checked && openBodyStage.Enabled;
        layout.Controls.Add(openBodyStage);

        whole.Name = "importWholeMesh";
        parts.Name = "importMeshParts";
        var meshOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
        meshOptions.Controls.AddRange([whole, parts]);
        meshInputs.Controls.Add(StudioStyle.Heading("网格导入方式", 10));
        meshInputs.Controls.Add(meshOptions);
        wholeMeshRow = new StudioFileField("整身 GLB", mesh, ".glb");
        headMeshRow = new StudioFileField("头部 GLB（可选）", headMesh, ".glb");
        bodyMeshRow = new StudioFileField("身体 GLB（可选）", bodyMesh, ".glb");
        meshInputs.Controls.Add(wholeMeshRow);
        meshInputs.Controls.Add(headMeshRow);
        meshInputs.Controls.Add(bodyMeshRow);
        meshInputs.Controls.Add(new StudioFileField("头部模板 DNA", headTemplate, ".dna"));
        bodyTemplateRow = new StudioFileField("身体模板 DNA", bodyTemplate, ".dna");
        meshInputs.Controls.Add(bodyTemplateRow);
        dnaReplace.Name = "importDnaReplace";
        dnaMeshFit.Name = "importDnaMeshFit";
        dnaBodyFit.Name = "importDnaBodyFit";
        var dnaOptions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
        dnaOptions.Controls.AddRange([dnaReplace, dnaMeshFit, dnaBodyFit]);
        dnaInputs.Controls.Add(dnaOptions);
        dnaHeadRow = new StudioFileField("头部 DNA", head, ".dna");
        dnaInputs.Controls.Add(dnaHeadRow);
        dnaDonorRow = new StudioFileField("拟合用的头部绑定模板 DNA", dnaDonor, ".dna");
        dnaInputs.Controls.Add(dnaDonorRow);
        dnaInputs.Controls.Add(new StudioFileField("身体 DNA", body, ".dna"));
        dnaBodyDonorRow = new StudioFileField("拟合用的身体绑定模板 DNA", dnaBodyDonor, ".dna");
        dnaBodyHeadRow = new StudioFileField("装配头部 DNA（留空沿用当前头部）", dnaBodyHead, ".dna");
        dnaInputs.Controls.Add(dnaBodyDonorRow);
        dnaInputs.Controls.Add(dnaBodyHeadRow);
        templateInputs.Controls.Add(new StudioFileField("同拓扑头部 OBJ", templateMesh, ".obj"));
        templateInputs.Controls.Add(new StudioFileField("原网格的绑定 DNA", templateBinding, ".dna"));
        templateInputs.Controls.Add(new StudioFileField("完整头部模板 DNA", templateDonor, ".dna"));
        projectInputs.Controls.Add(new StudioFileField("本地拟合工程", project, FitProject.Extension));
        projectInputs.Controls.Add(rematchBody);
        identityInputs.Controls.Add(new StudioFileField("UE Identity .uasset", identity, ".uasset"));
        identityInputs.Controls.Add(new StudioFileField("本机 UE 命令行编辑器", identityEditor, ".exe", "UnrealEditor-Cmd.exe"));
        identityInputs.Controls.Add(new StudioFileField("完整头部模板 DNA（仅已解算时）", identityDonor, ".dna"));
        identityInputs.Controls.Add(new StudioFileField("身体 DNA（可选）", identityBody, ".dna"));
        identityOptions.Padding = new Padding(8, 5, 8, 7);
        identityOptions.BackColor = StudioStyle.Raised;
        identityOptions.Controls.Add(StudioStyle.Heading("解算拟合选项", 10));
        identityOptions.Controls.AddRange([identityEyes, identityTeeth, identityMetric]);
        identityInputs.Controls.Add(identityOptions);
        layout.Controls.Add(meshInputs);
        layout.Controls.Add(templateInputs);
        layout.Controls.Add(projectInputs);
        layout.Controls.Add(identityInputs);
        layout.Controls.Add(dnaInputs);
        layout.Controls.Add(preserveHeadSize);
        layout.Controls.Add(BuildImportOverlaySettings());

        apply.Name = "characterImportApply";
        apply.Margin = new Padding(0, 3, 0, 4);
        apply.Dock = DockStyle.Fill;
        hint.Name = "characterImportStatus";
        hint.MaximumSize = new Size(330, 0);
        var footer = Rows();
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new Padding(12, 1, 12, 8);
        footer.BackColor = StudioStyle.Raised;
        comparison.Name = "importComparison";
        comparison.AccessibleName = "视口对照";
        compareFitted.Name = "importCompareFitted";
        compareSource.Name = "importCompareSource";
        inspectFit.Name = "importInspectFit";
        inspectFit.Click += (_, _) => InspectFitRequested?.Invoke();
        comparison.Controls.AddRange([compareFitted, compareSource, compareOverlay, inspectFit]);
        compareFitted.Click += (_, _) => CompareRequested?.Invoke(false);
        compareSource.Click += (_, _) => CompareRequested?.Invoke(true);
        compareOverlay.Click += (_, _) => OverlayRequested?.Invoke();
        traceFace.Name = "importTraceFace";
        openFaceTracking.Name = "importOpenFaceTracking";
        traceFace.Click += (_, _) => TraceFaceRequested?.Invoke();
        openFaceTracking.Click += (_, _) => OpenFaceTrackingRequested?.Invoke();
        trackingActions.Controls.AddRange([traceFace, openFaceTracking]);
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        footer.Controls.Add(comparison);
        footer.Controls.Add(trackingActions);
        footer.Controls.Add(apply);
        footer.Controls.Add(hint);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(layout);
        filePage.Controls.Add(scroll);
        filePage.Controls.Add(footer);
        closeInspection.Name = "importCloseFitInspection";
        closeInspection.Dock = DockStyle.Fill;
        closeInspection.Click += (_, _) => CloseInspectionRequested?.Invoke();
        var inspectionFooter = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(12, 4, 12, 8),
            BackColor = StudioStyle.Raised };
        inspectionFooter.Controls.Add(closeInspection);
        inspectionPage.Controls.Add(inspectionHost);
        inspectionPage.Controls.Add(inspectionFooter);
        Controls.Add(filePage);
        Controls.Add(inspectionPage);

        foreach (var choice in choices)
            choice.CheckedChanged += (_, _) => UpdateSelection();
        restoreMode.CheckedChanged += (_, _) => { if (restoreMode.Checked) CheckRestoreTools(); };
        restoreEditor.TextChanged += (_, _) => { if (restoreMode.Checked) CheckRestoreTools(); };
        foreach (var choice in new[] { dnaReplace, dnaMeshFit, dnaBodyFit })
            choice.CheckedChanged += (_, _) => UpdateSelection();
        whole.CheckedChanged += (_, _) => UpdateSelection();
        rematchBody.CheckedChanged += (_, _) => UpdateSelection();
        foreach (var field in new[] { restoreMesh, restoreTemplate, mesh, headMesh, bodyMesh, headTemplate, bodyTemplate, head, body, templateMesh, templateBinding,
                     templateDonor, project, identity, identityEditor, identityBody, identityDonor, dnaDonor, dnaBodyDonor, dnaBodyHead })
            field.TextChanged += (_, _) => UpdateSelection();
        apply.Click += (_, _) =>
        {
            if (GetRequest() is { } request)
                ApplyRequested?.Invoke(request);
        };
        EnabledChanged += (_, _) => apply.Enabled = Enabled && GetRequest() is not null;
        UpdateSelection();
    }

    internal string BodyTemplateSelection => bodyTemplate.Text;
    internal string LocalEditorSelection => identityEditor.Text;

    internal void SetBodyStageAvailable(bool available)
    {
        openBodyStage.Enabled = available;
        openBodyStage.Visible = meshMode.Checked && available;
    }

    internal void SuggestIdentityEditor(string? path)
    {
        if (identityEditor.TextLength == 0 && path is not null)
            identityEditor.Text = path;
        if (restoreEditor.TextLength == 0 && path is not null)
            restoreEditor.Text = path;
    }

    internal HeadRestoreTools? CheckRestoreTools()
    {
        var tools = HeadRestoreTools.Find(restoreEditor.Text.Trim(), out string issue);
        restoreEnvironment.Text = tools is null ? issue : "本机 Creator、面部追踪和求解桥接已就绪。";
        restoreEnvironment.ForeColor = tools is null ? StudioStyle.Text : StudioStyle.Muted;
        return tools;
    }

    internal void SuggestTemplate(string? path)
    {
        if (File.Exists(path))
        {
            foreach (var field in new[] { restoreTemplate, headTemplate, templateDonor, dnaDonor })
                if (field.TextLength == 0 || string.Equals(field.Text, suggestedHeadTemplate, StringComparison.OrdinalIgnoreCase))
                    field.Text = path;
            suggestedHeadTemplate = path;
        }
        string body = Path.Combine(AppContext.BaseDirectory, "本地模板", "整身-身体.dna");
        if (bodyTemplate.TextLength == 0 && File.Exists(body))
            bodyTemplate.Text = body;
    }

    internal void SetStatus(string message) => hint.Text = message;

    internal void ShowRestoreReview(Control? review)
    {
        filePage.Visible = review is null;
        if (review is null) return;
        Controls.Add(review);
        review.BringToFront();
    }

    private bool allowComparisonOverlay = true;

    internal void SetWholeComparison(WholeFitReference? reference, bool original, bool headComparison = false,
        bool overlay = false, bool allowOverlay = true)
    {
        allowComparisonOverlay = allowOverlay;
        hasWholeComparison = reference is not null || headComparison;
        compareSource.Text = reference switch
        {
            { BodyOnly: not null } => "原始身体",
            { Split: not null } => "原始头身",
            not null => "原始整身",
            _ => "原始头部"
        };
        compareOverlay.Checked = overlay;
        compareFitted.Checked = !original && !overlay;
        compareSource.Checked = original && !overlay;
        UpdateReviewActions();
    }

    internal void SetFitInspectionAvailable(bool available, bool marking)
    {
        hasFitInspection = available;
        closeInspection.Enabled = !marking;
        UpdateReviewActions();
    }

    internal void SetFaceTrackingAvailable(bool saved)
    {
        hasFaceTracking = saved;
        traceFace.Text = saved ? "重新追踪面部" : "追踪面部特征";
        UpdateReviewActions();
    }

    internal void ShowFitInspection(Control? review)
    {
        if (review is not null)
            inspectionHost.Controls.Add(review);
        filePage.Visible = review is null;
        inspectionPage.Visible = review is not null;
    }

    private void UpdateReviewActions()
    {
        bool showComparison = (meshMode.Checked || projectMode.Checked || restoreMode.Checked) && hasWholeComparison;
        bool showInspection = (meshMode.Checked || projectMode.Checked || restoreMode.Checked) && hasFitInspection;
        compareFitted.Visible = compareSource.Visible = showComparison;
        compareOverlay.Visible = showComparison && allowComparisonOverlay;
        bool revealOverlay = compareOverlay.Visible && compareOverlay.Checked && !overlaySettings.Visible;
        overlaySettings.Visible = compareOverlay.Visible && compareOverlay.Checked;
        if (revealOverlay && overlaySettings.Parent?.Parent is ScrollableControl scroll)
            scroll.ScrollControlIntoView(overlaySettings);
        inspectFit.Visible = showInspection;
        trackingActions.Visible = showInspection;
        openFaceTracking.Visible = showInspection && hasFaceTracking;
        comparison.Visible = showComparison || showInspection;
    }

    internal void SetBoundHeadAvailable(bool available)
    {
        hasBoundHead = available;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        restoreInputs.Visible = restoreMode.Checked;
        meshInputs.Visible = meshMode.Checked;
        UpdateReviewActions();
        templateInputs.Visible = templateMode.Checked;
        projectInputs.Visible = projectMode.Checked;
        identityInputs.Visible = identityMode.Checked;
        identityOptions.Visible = identityMode.Checked && Existing(identityDonor.Text, ".dna") is not null;
        dnaInputs.Visible = dnaMode.Checked;
        bool fitBody = whole.Checked || !string.IsNullOrWhiteSpace(bodyMesh.Text);
        preserveHeadSize.Visible = restoreMode.Checked || meshMode.Checked && !fitBody ||
            dnaMode.Checked && dnaReplace.Checked && string.IsNullOrWhiteSpace(body.Text) || projectMode.Checked && rematchBody.Checked;
        wholeMeshRow.Visible = whole.Checked;
        headMeshRow.Visible = bodyMeshRow.Visible = !whole.Checked;
        bodyTemplateRow.Visible = fitBody;
        dnaHeadRow.Visible = !dnaBodyFit.Checked;
        dnaDonorRow.Visible = dnaMeshFit.Checked;
        dnaBodyDonorRow.Visible = dnaBodyHeadRow.Visible = dnaBodyFit.Checked;
        apply.Text = restoreMode.Checked ? "自动还原" : meshMode.Checked ? "自动拟合" : templateMode.Checked ? "应用头部模板" :
            projectMode.Checked ? (rematchBody.Checked ? "另存配身副本…" : "打开并继续拟合") : identityMode.Checked ? "导入 Identity" :
            dnaBodyFit.Checked || dnaMeshFit.Checked ? "拟合并应用" : "应用 DNA";
        apply.Enabled = Enabled && GetRequest() is not null;
        hint.Text = restoreMode.Checked ? "选择中性头模。带蒙皮的 GLB 使用文件的默认姿势，还原后自动配身。可同步还原内嵌基础色。" :
            meshMode.Checked ? (whole.Checked ? "选择中性 A 姿势整身 GLB 及本机的头身模板。" :
            !fitBody ? "只填头部 GLB 时自动匹配默认身体，也可加入自己的身体 GLB。" :
            string.IsNullOrWhiteSpace(headMesh.Text) ? "只填身体 GLB 时，使用所选头部模板并更新头颈绑定。" :
            "头身 GLB 须使用相同坐标、单位和朝向。请选择中性 A 姿势，沿领口对齐后再拟合。") : templateMode.Checked ?
            "OBJ 必须保留模板的顶点编号和多边形顺序。应用后得到带绑定的 LOD0 头部。" : projectMode.Checked ?
            (rematchBody.Checked ? "副本沿用工程内的头部和贴图，身体从默认模板重新匹配。" : "打开原工程，保留其中已保存的身体。") : identityMode.Checked ?
            "选择原 UE 项目 Content 内的 Identity。已绑定时读内嵌 DNA，仅已解算时用完整头部模板拟合。选择兼容身体 DNA 可装配整人。" :
            dnaBodyFit.Checked ? (hasBoundHead ?
                "用源身体 DNA 的比例拟合独立身体模板。装配头部留空时保留当前头部、材质和姿势。" :
                "用源身体 DNA 的比例拟合独立身体模板。请填写兼容的装配头部 DNA，或先打开已有绑定头部。") :
            dnaMeshFit.Checked ? "读取源头部的中性网格，用模板的表情绑定拟合。可选身体 DNA 装配。" :
            "直接应用源头部的形状和绑定。可选身体 DNA 一起装配。";
    }

    private CharacterImportRequest? GetRequest()
    {
        if (restoreMode.Checked)
            return Existing(restoreMesh.Text, ".glb") is { } source && Existing(restoreTemplate.Text, ".dna") is { } template
                ? new(CharacterImportKind.RestoreHead, source, template, RestoreBaseColor: restoreColor.Checked, PreserveHeadSize: preserveHeadSize.Checked) : null;
        if (meshMode.Checked)
        {
            if (Existing(headTemplate.Text, ".dna") is not { } faceTemplate)
                return null;
            if (whole.Checked)
                return Existing(mesh.Text, ".glb") is { } fullSource && Existing(bodyTemplate.Text, ".dna") is { } wholeTemplate
                    ? new(CharacterImportKind.FittedWhole, fullSource, faceTemplate, wholeTemplate) : null;
            var headSource = Existing(headMesh.Text, ".glb");
            if (headSource is null && !string.IsNullOrWhiteSpace(headMesh.Text))
                return null;
            if (string.IsNullOrWhiteSpace(bodyMesh.Text))
                return headSource is not null ? new(CharacterImportKind.FittedHead, headSource, faceTemplate, PreserveHeadSize: preserveHeadSize.Checked) : null;
            if (Existing(bodyMesh.Text, ".glb") is not { } bodySource || Existing(bodyTemplate.Text, ".dna") is not { } figureTemplate)
                return null;
            return headSource is null
                ? new(CharacterImportKind.FittedBodyOnly, bodySource, faceTemplate, figureTemplate)
                : new(CharacterImportKind.FittedParts, headSource, faceTemplate, figureTemplate, BodyMesh: bodySource);
        }
        if (templateMode.Checked)
            return Existing(templateMesh.Text, ".obj") is { } obj && Existing(templateBinding.Text, ".dna") is { } binding &&
                Existing(templateDonor.Text, ".dna") is { } donor
                ? new(CharacterImportKind.TemplateMesh, obj, donor, Binding: binding) : null;
        if (projectMode.Checked)
            return Existing(project.Text, FitProject.Extension) is { } projectPath
                ? new(CharacterImportKind.FitProject, projectPath, PreserveHeadSize: preserveHeadSize.Checked, RematchBody: rematchBody.Checked) : null;
        if (identityMode.Checked)
        {
            if (Existing(identity.Text, ".uasset") is not { } asset || Existing(identityEditor.Text, ".exe") is not { } editor ||
                !UnrealIdentityImport.IsEditor(editor))
                return null;
            string? figure = Existing(identityBody.Text, ".dna");
            string? donor = Existing(identityDonor.Text, ".dna");
            if ((!string.IsNullOrWhiteSpace(identityBody.Text) && figure is null) ||
                (!string.IsNullOrWhiteSpace(identityDonor.Text) && donor is null))
                return null;
            return new(CharacterImportKind.UnrealIdentity, asset, HeadTemplate: donor, Body: figure, Editor: editor,
                IdentityOptions: new(identityEyes.Checked, identityTeeth.Checked, identityMetric.Checked));
        }
        if (!dnaMode.Checked)
            return null;
        string? bodyPath = Existing(body.Text, ".dna");
        if (!string.IsNullOrWhiteSpace(body.Text) && bodyPath is null)
            return null;
        if (dnaBodyFit.Checked)
        {
            string? attachment = Existing(dnaBodyHead.Text, ".dna");
            if (attachment is null && (!hasBoundHead || !string.IsNullOrWhiteSpace(dnaBodyHead.Text)))
                return null;
            return bodyPath is not null && Existing(dnaBodyDonor.Text, ".dna") is { } donor
                ? new(CharacterImportKind.DnaBodyFit, bodyPath, BodyTemplate: donor, AttachmentHead: attachment) : null;
        }
        if (Existing(head.Text, ".dna") is not { } headPath)
            return null;
        if (dnaMeshFit.Checked)
            return Existing(dnaDonor.Text, ".dna") is { } fitDonor
                ? new(CharacterImportKind.DnaMeshFit, headPath, HeadTemplate: fitDonor, Body: bodyPath) : null;
        return bodyPath is null ? new(CharacterImportKind.HeadDna, headPath, PreserveHeadSize: preserveHeadSize.Checked) : new(CharacterImportKind.DnaPair, headPath, Body: bodyPath);
    }

    private static string? Existing(string input, string extension)
    {
        string path = input.Trim().Trim('"');
        return path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && File.Exists(path) ? path : null;
    }

    private static TextBox FileBox(string name) => new() { Name = name };

    private static CheckBox FitOption(string name, string label, bool selected) => new StudioCheckBox()
    {
        Name = name, Text = label, Checked = selected, AutoSize = true, ForeColor = StudioStyle.Text,
        Margin = new Padding(0, 3, 0, 2)
    };

    private static TableLayoutPanel Rows()
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return panel;
    }

}
