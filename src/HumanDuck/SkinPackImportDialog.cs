using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal sealed class SkinPackImportDialog : Form
{
    private readonly Dictionary<string, ComboBox> selectors = [];
    private readonly TextBox title, tags;
    private readonly CheckBox tone;
    private readonly Dictionary<string, ComboBox> cavities = [];
    private readonly SemaphoreSlim previewQueue = new(1, 1);
    internal string PackName => title.Text.Trim();
    internal string Tags => tags.Text.Trim();
    internal bool IncludeTone => tone.Checked;
    internal Dictionary<string, MaterialCavityEncoding> Cavity => cavities.ToDictionary(p => p.Key,
        p => p.Value.SelectedIndex == 1 ? MaterialCavityEncoding.CreatorPacked : MaterialCavityEncoding.Visibility);
    internal Dictionary<string, string> Mapping => selectors.Where(p => p.Value.SelectedItem is Input)
        .ToDictionary(p => p.Key, p => ((Input)p.Value.SelectedItem!).Path);
    private sealed record Input(string Path, string Title) { public override string ToString() => Title; }

    internal SkinPackImportDialog(string folder)
    {
        Text = "皮肤套装入库";
        BackColor = StudioStyle.Surface; ForeColor = StudioStyle.Text;
        Font = SystemFonts.MessageBoxFont!;
        StartPosition = FormStartPosition.CenterParent; MinimizeBox = MaximizeBox = false;
        ClientSize = new Size(650, 690); MinimumSize = new Size(500, 430);
        var inputs = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System })
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
            .Select(path => new Input(path, Path.GetRelativePath(folder, path))).OrderBy(i => i.Title).ToArray();
        if (inputs.Length == 0) throw new InvalidDataException("这个文件夹没有 PNG 或 JPEG 贴图。");
        title = Field("skinPackName", Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), 80);
        tags = Field("skinPackTags", "", 160);
        tags.PlaceholderText = "如：自然、细纹";
        tone = BodyParameterStyle.Toggle("附带当前人物的肤色参数", "skinPackIncludeTone");
        var table = Stack(Property("套装名称", title), Property("搜索标签", tags),
            Property("UV 布局", StudioStyle.Label(SkinPack.Layout, StudioStyle.Text)), tone,
            StudioStyle.Label("底色采用 sRGB，法线采用 DirectX，粗糙度读取红通道。", StudioStyle.Muted));
        var expressionSlots = Stack();
        bool expressionMatched = false;
        var ok = StudioStyle.Button("保存到皮肤库", primary: true);
        ok.Name = "skinPackImportConfirm";
        void Check() => ok.Enabled = PackName.Length > 0 && Mapping.Count > 0;
        foreach (var slot in MaterialOverrides.Slots.OrderBy(s => s.Region))
        {
            var choices = new ComboBox { Name = "import_" + slot.Name, DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text, FlatStyle = FlatStyle.Flat };
            StudioStyle.Input(choices);
            var group = slot.Region == MaterialTextureRegion.FaceExpression ? expressionSlots : table;
            choices.Items.Add("跳过");
            choices.Items.AddRange(inputs);
            var matches = inputs.Where(i => Guess(i.Title) == slot.Name).ToArray();
            choices.SelectedIndex = matches.Length == 1 ? choices.Items.IndexOf(matches[0]) : 0;
            if (slot.Region == MaterialTextureRegion.FaceExpression && choices.SelectedIndex > 0) expressionMatched = true;
            selectors.Add(slot.Name, choices);
            var preview = new PictureBox { Size = new Size(36, 26), SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill,
                Margin = Padding.Empty, AccessibleName = SkinLibrary.Label(slot.Name) + "缩略图" };
            var entry = new TableLayoutPanel { Height = Math.Max(30, choices.PreferredHeight + 2), ColumnCount = 2, RowCount = 1 };
            entry.RowStyles.Add(new(SizeType.Absolute, entry.Height));
            entry.ColumnStyles.Add(new(SizeType.Absolute, 38)); entry.ColumnStyles.Add(new(SizeType.Percent, 100));
            entry.Controls.Add(preview, 0, 0); choices.Dock = DockStyle.Fill; entry.Controls.Add(choices, 1, 0);
            preview.Disposed += (_, _) => preview.Image?.Dispose();
            choices.SelectedIndexChanged += (_, _) => { Check(); _ = ShowImageAsync(choices, preview); };
            Shown += (_, _) => _ = ShowImageAsync(choices, preview);
            MaterialPanelControls.Add(group, Property(SkinLibrary.Label(slot.Name), entry, captionWidth: 120));
            if (slot.Kind == MaterialTextureKind.Cavity)
            {
                var encoding = SurfaceEditPanel.Selector(["灰度可见性", "Creator RGB"], "encoding_" + slot.Name);
                cavities.Add(slot.Name, encoding);
                var row = Property("凹隙编码", encoding, captionWidth: 120);
                row.Visible = choices.SelectedItem is Input;
                choices.SelectedIndexChanged += (_, _) => row.Visible = choices.SelectedItem is Input;
                MaterialPanelControls.Add(group, row);
            }
        }
        MaterialPanelControls.Add(table, new MaterialSection("skinPackExpressions", "面部表情贴图", expressionSlots, expanded: expressionMatched));
        title.TextChanged += (_, _) => Check();
        Check();
        var cancel = StudioStyle.Button("取消"); cancel.DialogResult = DialogResult.Cancel;
        ok.DialogResult = DialogResult.OK; AcceptButton = ok; CancelButton = cancel;
        var footer = StudioStyle.CommitRow(ok, cancel); footer.Dock = DockStyle.Bottom;
        var scroll = new Panel { AutoScroll = true, Dock = DockStyle.Fill, Padding = new(12) };
        scroll.Controls.Add(table); Controls.Add(scroll); Controls.Add(footer);
    }

    private static TextBox Field(string key, string value, int limit) => new() { Name = key,
        Text = value, MaxLength = limit, BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text };

    private async Task ShowImageAsync(ComboBox choice, PictureBox preview)
    {
        var previous = preview.Image; preview.Image = null; previous?.Dispose();
        if (choice.SelectedItem is not Input file) return;
        await previewQueue.WaitAsync();
        try
        {
            if (preview.IsDisposed || !ReferenceEquals(choice.SelectedItem, file)) return;
            var image = await Task.Run(() =>
            {
                byte[] bytes = SkinLibrary.ReadLimited(file.Path, MaterialTexture.FileLimit);
                var (_, w, h) = MaterialTexture.ReadHeader(bytes);
                if (w is <= 0 or > MaterialTexture.DimensionLimit || h is <= 0 or > MaterialTexture.DimensionLimit)
                    throw new InvalidDataException("贴图尺寸无效。");
                using var stream = new MemoryStream(bytes);
                using var original = new Bitmap(stream);
                return new Bitmap(original, new Size(36, 26));
            });
            if (!preview.IsDisposed && ReferenceEquals(choice.SelectedItem, file))
            {
                var old = preview.Image; preview.Image = image; old?.Dispose();
            }
            else image.Dispose();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        { if (!preview.IsDisposed) preview.AccessibleDescription = e.Message; }
        finally { previewQueue.Release(); }
    }

    internal static string? Guess(string relative)
    {
        string compact(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        string path = compact(Path.ChangeExtension(relative, null)!);
        string file = compact(Path.GetFileNameWithoutExtension(relative));
        foreach (var slot in MaterialOverrides.Slots)
            if (file == compact(slot.Name)) return slot.Name;
        bool body = path.Contains("body") || path.Contains("身体");
        bool head = path.Contains("face") || path.Contains("head") || path.Contains("面部") || path.Contains("头部");
        if (head == body) return null;
        for (int i = 1; i <= 3 && head; i++)
        {
            if (file.EndsWith("cm" + i) || file.EndsWith("deltacolor" + i)) return "face_delta_color_" + i;
            if (file.EndsWith("wm" + i) || file.EndsWith("deltanormal" + i)) return "face_delta_normal_" + i;
        }
        if (file.Contains("opengl") || file.Contains("normalgl")) return null;
        string? kind = file.Contains("rough") || file.Contains("粗糙") ? "roughness" :
            file.Contains("normal") || file.Contains("法线") ? "normal" :
            file.Contains("cavity") || file.Contains("凹隙") ? "cavity" :
            file.Contains("albedo") || file.Contains("basecolor") || file.Contains("diffuse") || file.Contains("底色") ? "base_color" : null;
        return kind is null ? null : (body ? "body_" : "face_") + kind;
    }
}
