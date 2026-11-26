using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal sealed class SkinLibraryPanel : UserControl
{
    internal SkinLibrary? Library { get; set; }
    internal event Action<string?>? Import;
    internal event Action<SkinPack, HashSet<string>>? Trial;
    internal Button Compare { get; } = StudioStyle.Button("按住对比");
    private readonly TextBox search = new() { Name = "skinLibrarySearch", BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text,
        BorderStyle = BorderStyle.FixedSingle, PlaceholderText = "名称、标签或部位" };
    private readonly ComboBox mode = SurfaceEditPanel.Selector(["整套皮肤", "只换肤质", "自选范围"], "skinLibraryMode");
    private readonly CheckedListBox slots = new() { Name = "skinLibrarySlots", Height = 90, CheckOnClick = true,
        BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text, BorderStyle = BorderStyle.FixedSingle };
    private readonly ListBox cards = new() { Name = "skinLibraryCards", Height = 148, IntegralHeight = false,
        AccessibleName = "皮肤套装，单击试用", DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 48,
        BorderStyle = BorderStyle.FixedSingle, BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text };
    private readonly Button previous = StudioStyle.Button("上一页"), next = StudioStyle.Button("下一页"), use = StudioStyle.Button("试用所选");
    private readonly Label feedback = StudioStyle.Label("", StudioStyle.Muted), pageText = StudioStyle.Label("", StudioStyle.Muted);
    private readonly FlowLayoutPanel paging;
    private readonly Dictionary<Guid, Bitmap> covers = [];
    private IReadOnlyList<SkinPack> all = [];
    private int page, version, coverVersion;
    private bool whole;
    private const int PageSize = 6;
    private sealed record Part(string Key) { public override string ToString() => SkinLibrary.Label(Key); }

    internal SkinLibraryPanel()
    {
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Margin = Padding.Empty;
        var import = StudioStyle.Button("导入文件夹…"); import.Name = "skinLibraryImport";
        import.Click += (_, _) => Import?.Invoke(null);
        Compare.Name = "skinLibraryCompare"; use.Name = "skinLibraryTry";
        Compare.Enabled = false;
        paging = Row(previous, pageText, next);
        feedback.AutoSize = false; feedback.AutoEllipsis = true; feedback.Height = 23;
        feedback.Name = "skinLibraryNotice";
        var content = Stack(Row(import, StudioStyle.Label("可拖入贴图文件夹", StudioStyle.Muted)),
            Property("搜索", search, captionWidth: 40), cards, paging, Property("试用范围", mode, captionWidth: 68),
            slots, Row(use, Compare), feedback);
        Controls.Add(content);
        search.TextChanged += (_, _) => { page = 0; ShowPage(); };
        previous.Click += (_, _) => { page--; ShowPage(); };
        next.Click += (_, _) => { page++; ShowPage(); };
        cards.DrawItem += Draw;
        cards.SelectedIndexChanged += (_, _) => UpdateParts();
        cards.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && cards.IndexFromPoint(e.Location) >= 0) Try(); };
        cards.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Try(); } };
        mode.SelectedIndexChanged += (_, _) => UpdateParts();
        slots.ItemCheck += (_, e) => use.Enabled = slots.CheckedItems.Count + (e.NewValue == CheckState.Checked ? 1 : -1) > 0;
        use.Click += (_, _) => Try();
        foreach (var control in Descendants(this))
        {
            control.AllowDrop = true;
            control.DragEnter += (_, e) => e.Effect = Folder(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
            control.DragDrop += (_, e) => { if (Folder(e) is { } folder) Import?.Invoke(folder); };
        }
        ShowPage();
        static string? Folder(DragEventArgs e) => e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
            Directory.Exists(files[0]) ? files[0] : null;
        static IEnumerable<Control> Descendants(Control root)
        {
            yield return root;
            foreach (Control child in root.Controls)
                foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = true };
        row.Controls.AddRange(controls); return row;
    }

    internal void SetTarget(bool hasBody) { whole = hasBody; UpdateParts(); }
    internal void Notice(string value, bool error = false)
    {
        feedback.Text = value; feedback.AccessibleDescription = value;
        feedback.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
    }
    internal async Task ReloadAsync(Guid? select = null)
    {
        if (Library is not {} lib) return;
        int requested = ++version;
        try
        {
            var (packs, skipped) = await Task.Run(() => (lib.List(out int count), count));
            if (IsDisposed || requested != version) return;
            all = packs;
            if (select.HasValue)
            {
                search.Clear(); page = Math.Max(0, all.ToList().FindIndex(p => p.Id == select)) / PageSize;
            }
            ShowPage(select);
            Notice(skipped > 0 ? $"有 {skipped} 份套装清单无法读取。" :
                select.HasValue ? "套装已入库，可在本人物库中试用。" : all.Count == 0 ? "从贴图文件夹创建第一套皮肤。" : "", skipped > 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { if (requested == version && !IsDisposed) Notice(e.Message, true); }
    }

    private void ShowPage(Guid? select = null)
    {
        var result = all.Where(p => (p.Name + " " + p.Tags + " " + p.Coverage).Contains(search.Text.Trim(),
            StringComparison.OrdinalIgnoreCase)).ToList();
        int pages = Math.Max(1, (result.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        paging.Visible = pages > 1; previous.Enabled = page > 0; next.Enabled = page + 1 < pages;
        pageText.Text = $"{page + 1} / {pages}";
        var items = result.Skip(page * PageSize).Take(PageSize).ToArray();
        cards.BeginUpdate();
        try
        {
            cards.Items.Clear(); cards.Items.AddRange(items);
            cards.SelectedItem = items.FirstOrDefault(p => p.Id == select);
            cards.Visible = items.Length != 0;
            cards.Height = Math.Min(3, items.Length) * cards.ItemHeight + 2;
        }
        finally { cards.EndUpdate(); }
        UpdateParts(); _ = LoadCoversAsync(items);
    }
    private async Task LoadCoversAsync(SkinPack[] items)
    {
        int requested = ++coverVersion;
        if (Library is not {} lib) return;
        var loaded = await Task.Run(() =>
        {
            var result = new Dictionary<Guid, Bitmap>();
            foreach (var p in items)
                try
                {
                    byte[] data = SkinLibrary.ReadLimited(lib.Preview(p.Id), 192 * 1024);
                    var (_, w, h) = MaterialTexture.ReadHeader(data);
                    if (w != 144 || h != 88) continue;
                    using var stream = new MemoryStream(data);
                    using var image = new Bitmap(stream);
                    result[p.Id] = new Bitmap(image);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException) { }
            return result;
        });
        if (!IsDisposed && requested == coverVersion)
        {
            foreach (var image in covers.Values) image.Dispose();
            covers.Clear();
            foreach (var pair in loaded) covers.Add(pair.Key, pair.Value);
            cards.Invalidate();
        }
        else foreach (var image in loaded.Values) image.Dispose();
    }
    private void Draw(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= cards.Items.Count) return;
        var p = (SkinPack)cards.Items[e.Index];
        bool selected = e.State.HasFlag(DrawItemState.Selected);
        using var brush = new SolidBrush(selected ? StudioStyle.Hover : StudioStyle.InputFill);
        e.Graphics.FillRectangle(brush, e.Bounds);
        if (covers.TryGetValue(p.Id, out var cover)) e.Graphics.DrawImage(cover, 3, e.Bounds.Y + 2, 72, 44);
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        var rect = new Rectangle(80, e.Bounds.Y + 4, Math.Max(1, e.Bounds.Width - 84), 20);
        TextRenderer.DrawText(e.Graphics, p.Name, cards.Font, rect, selected ? StudioStyle.Accent : StudioStyle.Text, flags);
        rect.Y += 20; TextRenderer.DrawText(e.Graphics, p.Coverage + "  ·  " + p.Resolution, cards.Font, rect, StudioStyle.Muted, flags);
        e.DrawFocusRectangle();
    }
    private void UpdateParts()
    {
        slots.Items.Clear(); slots.Visible = mode.SelectedIndex == 2 && cards.SelectedItem is not null;
        if (cards.SelectedItem is SkinPack pack)
        {
            foreach (var s in pack.Slots)
            {
                var slot = SkinLibrary.Slot(s.Slot);
                if ((whole || slot.Region != MaterialTextureRegion.Body) && (mode.SelectedIndex != 1 || SkinLibrary.IsDetail(slot.Kind)))
                    slots.Items.Add(new Part(s.Slot), true);
            }
            if (pack.Tone is not null && mode.SelectedIndex != 1) slots.Items.Add(new Part(SkinPack.ToneKey), true);
        }
        use.Enabled = slots.CheckedItems.Count != 0;
    }
    private void Try()
    {
        if (cards.SelectedItem is not SkinPack pack) return;
        var keys = slots.CheckedItems.Cast<Part>().Select(p => p.Key).ToHashSet();
        if (keys.Count > 0) Trial?.Invoke(pack, keys);
        else Notice("这套皮肤没有符合当前试用范围的项目。");
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) foreach (var image in covers.Values) image.Dispose();
        base.Dispose(disposing);
    }
}
