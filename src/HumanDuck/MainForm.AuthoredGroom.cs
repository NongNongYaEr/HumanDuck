namespace HumanDuck;

internal sealed partial class MainForm
{
    internal void SetAuthoredWardrobeGroom(AuthoredGroomSlot slot, UnrealAuthoredGroom? link)
    {
        if (wardrobeEditor is not { Character: not null } editor || busy || closing || viewportFailed || link?.IsValid == false)
            return;
        var current = editor.State.AuthoredGrooms ?? AuthoredGroomWardrobe.Empty;
        var next = current.With(slot, link);
        ChangeWardrobe(editor, editor.State with { AuthoredGrooms = next.IsEmpty ? null : next });
    }

    private void ChooseAuthoredWardrobeGroom()
    {
        if (wardrobeEditor is not { Character: not null } editor || busy || closing)
            return;

        using var dialog = new Form
        {
            Text = "关联原生毛发", ClientSize = new Size(660, 350), AutoScaleMode = AutoScaleMode.Dpi,
            FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false
        };
        StudioStyle.Dialog(dialog);
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
        var slots = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top, AccessibleName = "毛发槽" };
        var values = Enum.GetValues<AuthoredGroomSlot>();
        slots.Items.AddRange(values.Select(slot => (object)slot.Label()).ToArray());
        var groom = PathInput("Groom 资产引用");
        var binding = PathInput("原 Groom Binding 引用");
        var source = PathInput("源头部骨骼网格引用");
        var section = new NumericUpDown { Minimum = -1, Maximum = UnrealGroomAsset.MaximumSection, Width = 86,
            AccessibleName = "匹配区段，负一自动" };
        StudioStyle.Input(section);
        var apply = StudioStyle.Button("保存关联", primary: true);
        var remove = StudioStyle.Button("移除关联");
        var cancel = StudioStyle.Button("取消");
        cancel.DialogResult = DialogResult.Cancel;
        fields.Controls.Add(StudioStyle.Label("从 UE 内容浏览器复制引用。保存关联后，在衣橱应用并用 UE Lumen 查看。", StudioStyle.Muted));
        Add("毛发槽", slots);
        Add("Groom 资产", groom);
        Add("原 Groom Binding（可选）", binding);
        Add("源头部骨骼网格（可选）", source);
        Add("匹配区段（−1 自动）", section);
        fields.Controls.Add(StudioStyle.Label("关联原 Binding 可沿用它的源头和匹配区段。", StudioStyle.Muted));
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        buttons.Controls.AddRange([apply, remove, cancel]);
        fields.Controls.Add(buttons);
        dialog.Controls.Add(fields);
        dialog.AcceptButton = apply;
        dialog.CancelButton = cancel;

        var working = editor.State.AuthoredGrooms ?? AuthoredGroomWardrobe.Empty;
        AuthoredGroomSlot Slot() => values[slots.SelectedIndex];
        slots.SelectedIndexChanged += (_, _) =>
        {
            var current = working[Slot()];
            groom.Text = current?.Groom ?? "";
            binding.Text = current?.Binding ?? "";
            source.Text = current?.SourceMesh ?? "";
            section.Value = current?.MatchingSection ?? -1;
            remove.Enabled = current is not null;
            Refresh();
        };
        foreach (var input in new[] { groom, binding, source })
            input.TextChanged += (_, _) => Refresh();
        apply.Click += (_, _) =>
        {
            string? path = UnrealAssetReference.Normalize(groom.Text);
            if (path is null)
                return;
            var previous = working[Slot()];
            SetAuthoredWardrobeGroom(Slot(), new(path, UnrealAssetReference.Normalize(source.Text),
                section.Value < 0 ? null : (int)section.Value, UnrealAssetReference.Normalize(binding.Text),
                previous?.Groom == path ? previous.Materials : null));
            dialog.DialogResult = DialogResult.OK;
        };
        remove.Click += (_, _) =>
        {
            SetAuthoredWardrobeGroom(Slot(), null);
            dialog.DialogResult = DialogResult.OK;
        };
        slots.SelectedIndex = wardrobeEditPanel.Slot switch
        {
            WardrobeSlot.Eyebrows => Array.IndexOf(values, AuthoredGroomSlot.Eyebrows),
            WardrobeSlot.Beard => Array.IndexOf(values, AuthoredGroomSlot.Beard),
            WardrobeSlot.PeachFuzz => Array.IndexOf(values, AuthoredGroomSlot.PeachFuzz),
            _ => 0
        };
        dialog.ShowDialog(this);

        void Refresh() => apply.Enabled = UnrealAssetReference.Normalize(groom.Text) is not null &&
            ValidOptional(binding) && ValidOptional(source);
        static bool ValidOptional(TextBox field) =>
            string.IsNullOrWhiteSpace(field.Text) || UnrealAssetReference.Normalize(field.Text) is not null;
        static TextBox PathInput(string name) => new() { Dock = DockStyle.Top, MaxLength = 640, AccessibleName = name };
        void Add(string label, Control control)
        {
            fields.Controls.Add(StudioStyle.Label(label, StudioStyle.Text));
            fields.Controls.Add(control);
        }
    }
}
