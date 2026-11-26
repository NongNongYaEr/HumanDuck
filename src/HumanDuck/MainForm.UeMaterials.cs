namespace HumanDuck;

internal sealed partial class MainForm
{
    private void WireUnrealMaterialInstances()
    {
        var item = new ToolStripMenuItem("UE 材质实例替换…") { Name = "unrealMaterialInstancesMenu" };
        item.Click += (_, _) => _ = RequestMaterialToolAsync(CharacterMaterialTool.UeInstances);
        materialMenu.DropDownItems.Add(item);
    }

    internal void SetUnrealMaterialInstances(UnrealMaterialInstances? instances)
    {
        if (!CanImport || markingAnchor is not null || dna is not { } head || instances is { IsValid: false })
            return;
        if (instances is { IsDefault: true })
            instances = null;
        if (instances is null ? head.MaterialInstances is null : instances.Matches(head.MaterialInstances))
            return;
        // A target-project association is document metadata until its UE preview is requested.
        embeddedWardrobeDetached |= EmbeddedCharacterMatches;
        head.MaterialInstances = instances;
        if (baselineDna is not null)
            baselineDna.MaterialInstances = instances;
        currentLibraryCharacter = null;
        status.Text = "已保存 UE 材质关联 · 可另存人物或导出 UE 角色包";
        UpdateButtons();
    }

    private void ChooseUnrealMaterialInstances()
    {
        if (!CanImport || markingAnchor is not null || dna is not { } head)
            return;
        var selected = head.MaterialInstances;
        using var dialog = new Form { Name = "unrealMaterialInstancesDialog", Text = "UE 材质实例替换",
            ClientSize = new Size(850, 526), AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false };
        StudioStyle.Dialog(dialog);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(17), RowCount = 7 };
        content.ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int row = 0; row < 4; row++)
            content.RowStyles.Add(new(SizeType.AutoSize));
        content.RowStyles.Add(new(SizeType.Percent, 100));
        content.RowStyles.Add(new(SizeType.AutoSize));
        content.RowStyles.Add(new(SizeType.AutoSize));
        var heading = StudioStyle.Heading("本机 UE 材质实例");
        heading.Margin = new Padding(0, 0, 0, 6);
        var hint = StudioStyle.Label("从目标 UE 项目的内容浏览器复制材质实例引用。保存后可在当前工作区用本机 UE 装配并预览。",
            StudioStyle.Muted);
        hint.Margin = new Padding(0, 0, 0, 11);
        var enable = new StudioCheckBox { Name = "unrealMaterialInstancesEnabled", Text = "启用材质实例替换", AutoSize = true,
            ForeColor = StudioStyle.Text, Checked = selected?.Enabled == true, Margin = new Padding(0, 0, 0, 3) };
        var inherit = new StudioCheckBox { Name = "unrealMaterialInstancesInherit", Text = "继承人物参数与源贴图", AutoSize = true,
            ForeColor = StudioStyle.Text, Checked = selected?.InheritUiAndSource == true, Margin = new Padding(0, 0, 0, 8) };
        var pages = new TabControl { Dock = DockStyle.Fill, DrawMode = TabDrawMode.OwnerDrawFixed, Padding = new Point(13, 5),
            Name = "unrealMaterialInstanceGroups", Margin = new Padding(0, 0, 0, 9) };
        pages.DrawItem += (_, args) =>
        {
            bool active = args.Index == pages.SelectedIndex;
            using var background = new SolidBrush(active ? StudioStyle.Selected : StudioStyle.Raised);
            args.Graphics.FillRectangle(background, args.Bounds);
            TextRenderer.DrawText(args.Graphics, pages.TabPages[args.Index].Text, pages.Font, args.Bounds,
                active ? StudioStyle.Accent : StudioStyle.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };
        var inputs = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        AddPage("面部皮肤 · 6", UnrealMaterialGroup.Skin);
        AddPage("五官 · 7", UnrealMaterialGroup.Face);
        AddPage("身体 · 1", UnrealMaterialGroup.Body);

        var feedback = StudioStyle.Label("", StudioStyle.Muted);
        feedback.MaximumSize = new Size(810, 0);
        feedback.Margin = new Padding(0, 0, 0, 9);
        var save = StudioStyle.Button("保存关联", primary: true);
        save.Name = "unrealMaterialInstancesSave";
        save.DialogResult = DialogResult.OK;
        var preview = StudioStyle.Button("保存并预览");
        preview.Name = "unrealMaterialInstancesPreview";
        preview.DialogResult = DialogResult.Yes;
        var cancel = StudioStyle.Button("取消");
        cancel.DialogResult = DialogResult.Cancel;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.AddRange([save, preview, cancel]);
        content.Controls.Add(heading, 0, 0);
        content.Controls.Add(hint, 0, 1);
        content.Controls.Add(enable, 0, 2);
        content.Controls.Add(inherit, 0, 3);
        content.Controls.Add(pages, 0, 4);
        content.Controls.Add(feedback, 0, 5);
        content.Controls.Add(actions, 0, 6);
        dialog.Controls.Add(content);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        enable.CheckedChanged += (_, _) => Refresh();
        inherit.CheckedChanged += (_, _) => Refresh();
        foreach (var input in inputs.Values)
            input.TextChanged += (_, _) => Refresh();
        Refresh();
        var action = dialog.ShowDialog(this);
        if (action is not (DialogResult.OK or DialogResult.Yes))
            return;
        var slots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, input) in inputs)
            if (UnrealAssetReference.Normalize(input.Text) is { } path)
                slots.Add(key, path);
        SetUnrealMaterialInstances(new(enable.Checked, inherit.Checked, slots));
        if (action == DialogResult.Yes)
            _ = PreviewLinkedMaterialsAsync();

        void AddPage(string name, UnrealMaterialGroup group)
        {
            var page = new TabPage(name) { BackColor = StudioStyle.Surface, UseVisualStyleBackColor = false, AutoScroll = true };
            var rows = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, AutoSize = true, Padding = new Padding(10) };
            rows.ColumnStyles.Add(new(SizeType.Absolute, 144));
            rows.ColumnStyles.Add(new(SizeType.Percent, 100));
            rows.ColumnStyles.Add(new(SizeType.AutoSize));
            foreach (var definition in UnrealMaterialInstances.Definitions.Where(definition => definition.Group == group))
            {
                int row = rows.RowCount++;
                rows.RowStyles.Add(new(SizeType.Absolute, 35));
                var caption = StudioStyle.Label(definition.Label, StudioStyle.Text);
                caption.Anchor = AnchorStyles.Left;
                var field = new TextBox { Name = "unrealMaterialInstance_" + definition.Key, AccessibleName = definition.Label,
                    Dock = DockStyle.Top, MaxLength = 640, Margin = new Padding(0, 6, 8, 0), PlaceholderText = "使用 UE 模板材质" };
                if (selected?.Slots.TryGetValue(definition.Key, out string? saved) == true)
                    field.Text = saved;
                StudioStyle.Input(field);
                var clear = StudioStyle.Button("清除");
                clear.Anchor = AnchorStyles.Left;
                clear.Margin = Padding.Empty;
                clear.Click += (_, _) => field.Clear();
                rows.Controls.Add(caption, 0, row);
                rows.Controls.Add(field, 1, row);
                rows.Controls.Add(clear, 2, row);
                inputs.Add(definition.Key, field);
            }
            page.Controls.Add(rows);
            pages.TabPages.Add(page);
        }

        void Refresh()
        {
            inherit.Enabled = enable.Checked;
            int count = 0;
            bool invalid = false;
            foreach (var input in inputs.Values)
            {
                bool filled = !string.IsNullOrWhiteSpace(input.Text);
                bool valid = !filled || UnrealAssetReference.Normalize(input.Text) is not null;
                input.ForeColor = valid ? StudioStyle.Text : StudioStyle.Second;
                invalid |= !valid;
                if (filled)
                    count++;
            }
            save.Enabled = !invalid;
            preview.Enabled = !invalid && enable.Checked && count != 0 && wholeCharacter is not null;
            feedback.ForeColor = invalid ? StudioStyle.Second : StudioStyle.Muted;
            string mode = !enable.Checked ? "覆盖已关闭，关联会随人物保存。" : inherit.Checked
                ? "UE 在材质支持的参数上叠加人物外观和贴图。" : "UE 直接使用所选材质，空槽使用模板默认材质。";
            feedback.Text = invalid ? "请检查标出的 UE 对象引用。" : $"已关联 {count} / 14  ·  {mode}";
        }
    }

    private Task PreviewLinkedMaterialsAsync()
    {
        if (dna is not { } head || wholeCharacter is not { } character ||
            head.MaterialInstances is not { Enabled: true, Slots.Count: > 0 })
            return Task.CompletedTask;
        unrealTarget ??= UnrealCharacterTransfer.ReadTarget();
        if (unrealTarget is not { IsAvailable: true } && !SelectUnrealTarget())
            return Task.CompletedTask;
        return PreviewLinkedMaterialsAsync(unrealTarget!, head, character);
    }

    private async Task PreviewLinkedMaterialsAsync(UnrealTarget target, DnaDocument head, WholeCharacter character)
    {
        if (liveUnrealCancellation is not null)
        {
            StopLiveUnrealPreview(refresh: false);
            if (LiveUnrealPreviewTask is { } running)
                await running;
        }
        if (CanStartLiveUnreal && ReferenceEquals(dna, head) && ReferenceEquals(wholeCharacter, character))
        {
            if (!showWholeCharacter)
                await StartLiveFromHeadViewAsync(target.Editor, head, character, target.Project);
            else
                await (LiveUnrealPreviewTask = BeginLiveUnrealSession(target.Editor, head, character,
                    materialProject: target.Project));
        }
    }
}
