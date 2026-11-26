using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal sealed class TextureOverridePanel : UserControl
{
    private readonly CheckBox enableMaps = BodyParameterStyle.Toggle("基础贴图覆盖", "enableMaterialMaps");
    private readonly CheckBox enableExpression = BodyParameterStyle.Toggle("表情贴图覆盖", "enableExpressionMaps");
    private readonly ComboBox expression = new() { Name = "texturePreviewExpression", DropDownStyle = ComboBoxStyle.DropDownList, Width = 108 };
    private readonly Dictionary<(MaterialTextureRegion Region, MaterialTextureKind Kind), (Label File, Button Remove)> slots = [];
    private readonly Label feedback = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Button undo = StudioStyle.Button("撤销");
    private readonly Button redo = StudioStyle.Button("重做");
    private readonly Button apply = StudioStyle.Button("应用", primary: true);
    private readonly MaterialSection body;
    private readonly RadioButton previewFace, previewBody;
    private bool refreshing, hasBody;

    internal MaterialTextureRegion SelectedRegion => previewBody.Checked ? MaterialTextureRegion.Body : MaterialTextureRegion.Face;
    internal FitCheckPose Expression => (FitCheckPose)Math.Max(0, expression.SelectedIndex);
    internal event Action<MaterialTextureRegion, MaterialTextureKind, MaterialCavityEncoding>? BrowseRequested;
    internal event Action<MaterialTextureRegion, MaterialTextureKind>? RemoveRequested;
    internal event Action<MaterialTextureRegion, bool>? EnabledChangedByUser;
    internal event Action<bool>? HistoryRequested;
    internal event Action? TextureRegionChanged, ExpressionChanged, ApplyRequested, CancelRequested;

    internal TextureOverridePanel()
    {
        Name = "textureOverridePanel";
        Dock = DockStyle.Fill;
        BackColor = BodyParameterStyle.Panel;
        ForeColor = BodyParameterStyle.Text;
        var switches = Row(enableMaps, enableExpression);
        switches.Padding = new Padding(8, 4, 0, 2);
        (MaterialTextureKind Kind, string Label)[] baseMaps =
        [
            (MaterialTextureKind.BaseColor, "底色 · sRGB"), (MaterialTextureKind.Normal, "法线 · DirectX"),
            (MaterialTextureKind.Roughness, "粗糙度 · 红通道"), (MaterialTextureKind.Cavity, "凹隙")
        ];
        var face = Section("textureFaceSection", "头部基础贴图", MaterialTextureRegion.Face, baseMaps, expanded: true);
        body = Section("textureBodySection", "身体基础贴图", MaterialTextureRegion.Body, baseMaps, expanded: true);
        var cm = Section("textureCmSection", "表情色变 · CM", MaterialTextureRegion.FaceExpression,
            [(MaterialTextureKind.DeltaColor1, "CM1 · 线性差值"), (MaterialTextureKind.DeltaColor2, "CM2 · 线性差值"),
                (MaterialTextureKind.DeltaColor3, "CM3 · 线性差值")]);
        var wm = Section("textureWmSection", "表情皱纹 · WM", MaterialTextureRegion.FaceExpression,
            [(MaterialTextureKind.DeltaNormal1, "WM1 · 线性差值"), (MaterialTextureKind.DeltaNormal2, "WM2 · 线性差值"),
                (MaterialTextureKind.DeltaNormal3, "WM3 · 线性差值")]);
        var hint = StudioStyle.Label("选本地 PNG 或 JPEG。覆盖文件随人物与角色包保存。", BodyParameterStyle.Muted);
        hint.Margin = new Padding(1, 3, 0, 6);
        var scroll = MaterialPanelControls.Scroll(Stack(hint, face, body, cm, wm));
        var previews = Segments(("看头部", "texturePreviewFace", UpdateView),
            ("看整人", "texturePreviewBody", UpdateView));
        previewFace = (RadioButton)previews.Controls["texturePreviewFace"]!;
        previewBody = (RadioButton)previews.Controls["texturePreviewBody"]!;
        expression.Items.AddRange(["中性", "闭眼", "张嘴露齿", "微笑"]);
        StudioStyle.Input(expression);
        var preview = Stack(previews, Property("检查表情", expression));
        preview.Padding = new Padding(8, 0, 6, 2);
        var header = Stack(switches, preview);
        header.BackColor = BodyParameterStyle.Group;
        var cancel = StudioStyle.Button("取消");
        undo.Name = "textureUndo";
        redo.Name = "textureRedo";
        apply.Name = "textureApply";
        cancel.Name = "textureCancel";
        feedback.Height = 20;
        feedback.AutoSize = false;
        feedback.AutoEllipsis = true;
        var footer = Stack(feedback, Row(undo, redo, apply, cancel));
        footer.Dock = DockStyle.Bottom;
        footer.BackColor = BodyParameterStyle.Group;
        footer.Padding = new Padding(8, 3, 6, 4);
        Controls.Add(scroll);
        Controls.Add(footer);
        Controls.Add(header);

        enableMaps.CheckedChanged += (_, _) => OnEnabled(MaterialTextureRegion.Face, enableMaps.Checked);
        enableExpression.CheckedChanged += (_, _) => OnEnabled(MaterialTextureRegion.FaceExpression, enableExpression.Checked);
        expression.SelectedIndexChanged += (_, _) => { if (!refreshing) ExpressionChanged?.Invoke(); };
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        cancel.Click += (_, _) => CancelRequested?.Invoke();

        void UpdateView()
        {
            if (!refreshing)
                TextureRegionChanged?.Invoke();
        }
        void OnEnabled(MaterialTextureRegion region, bool enabled)
        {
            if (!refreshing)
                EnabledChangedByUser?.Invoke(region, enabled);
        }
    }

    internal void Begin(MaterialTextureRegion initialRegion, bool whole)
    {
        refreshing = true;
        try
        {
            hasBody = whole;
            body.Visible = whole;
            previewBody.Enabled = whole;
            previewFace.Checked = initialRegion != MaterialTextureRegion.Body || !whole;
            previewBody.Checked = !previewFace.Checked;
            expression.SelectedIndex = 0;
        }
        finally { refreshing = false; }
    }

    internal void Display(MaterialOverrides maps, bool canUndo, bool canRedo, bool dirty)
    {
        refreshing = true;
        try
        {
            body.Visible = hasBody;
            enableMaps.Checked = maps.Enabled;
            enableExpression.Checked = maps.ExpressionEnabled;
            foreach (var (slot, controls) in slots)
            {
                var map = maps.Get(slot.Region, slot.Kind);
                string format = map?.CavityEncoding == MaterialCavityEncoding.CreatorPacked ? "Creator RGB · " : "";
                controls.File.Text = map is null ? "使用当前材质" : $"{format}{map.Width} × {map.Height}  {map.FileName}";
                controls.File.AccessibleDescription = map is null ? null : format + map.FileName;
                controls.Remove.Enabled = map is not null;
            }
            undo.Enabled = canUndo;
            redo.Enabled = canRedo;
            apply.Enabled = dirty;
        }
        finally { refreshing = false; }
    }

    internal void SetStatus(string text, bool error = false)
    {
        feedback.Text = text;
        feedback.AccessibleDescription = text;
        feedback.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
    }

    private MaterialSection Section(string name, string caption, MaterialTextureRegion region,
        (MaterialTextureKind Kind, string Label)[] definitions, bool expanded = false)
    {
        var group = Stack();
        foreach (var (kind, label) in definitions)
        {
            var file = new Label { Name = $"{name}{kind}File", AutoEllipsis = true, Height = 20, ForeColor = BodyParameterStyle.Muted };
            var browse = StudioStyle.Button(kind == MaterialTextureKind.Cavity ? "灰度…" : "选择文件");
            browse.Name = $"{name}{kind}Browse";
            var remove = StudioStyle.Button("清除");
            remove.Name = $"{name}{kind}Remove";
            browse.Click += (_, _) => BrowseRequested?.Invoke(region, kind, MaterialCavityEncoding.Visibility);
            remove.Click += (_, _) => RemoveRequested?.Invoke(region, kind);
            var buttons = Row(browse, remove);
            if (kind == MaterialTextureKind.Cavity)
            {
                browse.AccessibleDescription = "选择灰度凹隙贴图，红通道越亮表示可见度越高";
                var creator = StudioStyle.Button("Creator…");
                creator.Name = $"{name}{kind}CreatorBrowse";
                creator.AccessibleDescription = "选择 MetaHuman Creator 的 RGB 三通道凹隙贴图";
                creator.Click += (_, _) => BrowseRequested?.Invoke(region, kind, MaterialCavityEncoding.CreatorPacked);
                buttons.Controls.Add(creator);
                buttons.Controls.SetChildIndex(creator, 1);
            }
            var row = Stack(Property(label, buttons), file);
            row.Margin = new Padding(0, 0, 0, 3);
            Add(group, row);
            slots.Add((region, kind), (file, remove));
        }
        return new MaterialSection(name, caption, group, expanded);
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }
}
