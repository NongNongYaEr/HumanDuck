using System.Drawing.Drawing2D;

namespace HumanDuck;

internal readonly record struct PresetFilter(string Category, bool Favorites = false, bool Uncategorized = false)
{
    internal bool Accepts(PresetOrganization item) =>
        (!Favorites || item.Favorite) && (!Uncategorized || item.Category.Length == 0) &&
        (Category.Length == 0 || Category.Equals(item.Category, StringComparison.CurrentCultureIgnoreCase));
}

internal sealed class PresetFilterBar : TableLayoutPanel
{
    private sealed record Choice(string Name, PresetFilter Filter)
    {
        public override string ToString() => Name;
    }

    private readonly ComboBox categories = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly Button previous = StudioStyle.Button("‹");
    private readonly Button next = StudioStyle.Button("›");
    private readonly Label page = StudioStyle.Label("", StudioStyle.Muted);
    private bool refreshing;

    internal PresetFilterBar(PresetGallery gallery, string prefix)
    {
        Dock = DockStyle.Fill;
        AutoSize = true;
        ColumnCount = 4;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        categories.Name = prefix + "Category";
        categories.AccessibleName = "预设分类";
        StudioStyle.Input(categories);
        Controls.Add(categories, 0, 0);
        previous.Name = prefix + "PreviousPage";
        previous.AccessibleName = "上一页预设";
        next.Name = prefix + "NextPage";
        next.AccessibleName = "下一页预设";
        page.Anchor = AnchorStyles.None;
        Controls.Add(previous, 1, 0);
        Controls.Add(page, 2, 0);
        Controls.Add(next, 3, 0);
        categories.SelectedIndexChanged += (_, _) =>
        {
            if (!refreshing && categories.SelectedItem is Choice choice)
                gallery.Filter(choice.Filter);
        };
        previous.Click += (_, _) => gallery.GoToPage(gallery.Page - 1);
        next.Click += (_, _) => gallery.GoToPage(gallery.Page + 1);
        gallery.ResultsChanged += RefreshPage;
        SetCategories([]);
        RefreshPage();

        void RefreshPage()
        {
            previous.Visible = next.Visible = page.Visible = gallery.PageCount > 1;
            previous.Enabled = gallery.Page > 0;
            next.Enabled = gallery.Page + 1 < gallery.PageCount;
            page.Text = $"{gallery.Page + 1}/{gallery.PageCount}";
        }
    }

    internal void SetCategories(IEnumerable<string> names)
    {
        var selected = (categories.SelectedItem as Choice)?.Filter ?? new("");
        Choice[] defaults = [new("全部预设", new("")), new("收藏", new("", Favorites: true)),
            new("未分类", new("", Uncategorized: true))];
        var options = defaults.Concat(names.Where(name => name.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(name => new Choice(name, new(name)))).ToArray();
        refreshing = true;
        try
        {
            categories.Items.Clear();
            categories.Items.AddRange(options);
            int index = Array.FindIndex(options, item => item.Filter == selected);
            categories.SelectedIndex = Math.Max(0, index);
        }
        finally { refreshing = false; }
    }
}

internal sealed class PresetOrganizationDialog : Form
{
    private readonly ComboBox category = new() { Dock = DockStyle.Fill, MaxLength = 80 };
    private readonly TextBox tags = new() { Dock = DockStyle.Fill, MaxLength = 320 };
    private readonly CheckBox favorite = new StudioCheckBox() { Text = "收藏", AutoSize = true, ForeColor = StudioStyle.Text };
    internal PresetOrganization Value => PresetOrganization.FromInput(category.Text, tags.Text, favorite.Checked);

    internal PresetOrganizationDialog(string name, PresetOrganization item, IEnumerable<string> categories)
    {
        Text = "预设分类与标签";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1,
            Padding = new Padding(14), MinimumSize = new Size(350, 0) };
        Controls.Add(layout);
        layout.Controls.Add(StudioStyle.Heading(name, 11));
        layout.Controls.Add(StudioStyle.Label("分类", StudioStyle.Text));
        category.AccessibleName = "预设分类";
        category.Items.AddRange(categories.Where(value => value.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray());
        category.Text = item.Category;
        StudioStyle.Input(category);
        layout.Controls.Add(category);
        layout.Controls.Add(StudioStyle.Label("标签（逗号分隔）", StudioStyle.Text));
        tags.AccessibleName = "预设标签";
        tags.Text = string.Join("，", item.Tags);
        StudioStyle.Input(tags);
        layout.Controls.Add(tags);
        favorite.Checked = item.Favorite;
        layout.Controls.Add(favorite);
        var save = StudioStyle.Button("保存", primary: true);
        var cancel = StudioStyle.Button("取消");
        save.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        AcceptButton = save;
        CancelButton = cancel;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([save, cancel]);
        layout.Controls.Add(actions);
    }
}

internal sealed class PresetHoverPreview(Func<LibraryCharacter, bool, Bitmap?> imageFor) : IDisposable
{
    private readonly System.Windows.Forms.Timer delay = new() { Interval = 240 };
    private PresetGalleryCard? card;
    private PresetOrganization metadata = PresetOrganization.Empty;
    private PreviewWindow? popup;
    private bool keyboard, wired;
    internal LibraryCharacter? Entry => card?.Entry;

    internal void Schedule(PresetGalleryCard target, PresetOrganization item)
    {
        Begin(target, item, fromKeyboard: false);
        delay.Start();
    }

    internal void PreviewFromKeyboard(PresetGalleryCard target, PresetOrganization item)
    {
        Begin(target, item, fromKeyboard: true);
        Show();
    }

    private void Begin(PresetGalleryCard target, PresetOrganization item, bool fromKeyboard)
    {
        Hide();
        card = target;
        metadata = item;
        keyboard = fromKeyboard;
        if (!wired)
        {
            delay.Tick += (_, _) => Show();
            wired = true;
        }
    }

    internal void Hide(PresetGalleryCard? target = null)
    {
        if (target is not null && target != card)
            return;
        delay.Stop();
        popup?.Hide();
        card = null;
    }

    internal void ImageReady(LibraryCharacter entry)
    {
        if (entry == Entry && popup is { Visible: true })
            popup.Invalidate();
    }

    private void Show()
    {
        delay.Stop();
        var pointer = Control.MousePosition;
        if (card is not { IsDisposed: false, Visible: true, Enabled: true, Entry: { } entry } target ||
            target.FindForm() is not { IsDisposed: false, Visible: true } owner ||
            !keyboard && (Control.MouseButtons != MouseButtons.None ||
                !target.RectangleToScreen(target.ClientRectangle).Contains(pointer)) ||
            keyboard && !target.Focused)
        {
            Hide();
            return;
        }
        popup ??= new PreviewWindow();
        int preview = target.LogicalToDeviceUnits(310);
        int gap = target.LogicalToDeviceUnits(14);
        var anchor = keyboard ? target.PointToScreen(new Point(target.Width, 0)) : pointer;
        var bounds = Screen.FromPoint(anchor).WorkingArea;
        var size = new Size(Math.Min(preview, bounds.Width), Math.Min(preview + target.LogicalToDeviceUnits(48), bounds.Height));
        int x = anchor.X + gap + size.Width <= bounds.Right ? anchor.X + gap : anchor.X - size.Width - gap;
        int y = Math.Clamp(anchor.Y + gap, bounds.Top, bounds.Bottom - size.Height);
        popup.Bounds = new(Math.Clamp(x, bounds.Left, bounds.Right - size.Width), y, size.Width, size.Height);
        popup.SetPreview(entry.Name, metadata, target.Font, () => imageFor(entry, target.ShowsBody));
        if (!popup.Visible)
            popup.Show(owner);
    }

    public void Dispose()
    {
        delay.Dispose();
        popup?.Dispose();
    }

    private sealed class PreviewWindow : Form
    {
        private string title = "", details = "";
        private Func<Bitmap?>? image;

        internal PreviewWindow()
        {
            Name = "presetHoverPreview";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = StudioStyle.Raised;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var result = base.CreateParams;
                result.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return result;
            }
        }

        internal void SetPreview(string name, PresetOrganization item, Font font, Func<Bitmap?> read)
        {
            title = item.Favorite ? $"★ {name}" : name;
            details = string.Join("  ·  ", new[] { item.Category }.Concat(item.Tags).Where(value => value.Length > 0));
            image = read;
            Font = font;
            Invalidate();
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0084) // WM_NCHITTEST
            {
                message.Result = -1;
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            int inset = LogicalToDeviceUnits(8);
            int caption = LogicalToDeviceUnits(44);
            var picture = new Rectangle(inset, inset, ClientSize.Width - 2 * inset, ClientSize.Height - caption - inset);
            if (image?.Invoke() is { } bitmap)
            {
                float scale = Math.Min(picture.Width / (float)bitmap.Width, picture.Height / (float)bitmap.Height);
                int width = (int)Math.Round(bitmap.Width * scale), height = (int)Math.Round(bitmap.Height * scale);
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawImage(bitmap, new Rectangle(picture.X + (picture.Width - width) / 2,
                    picture.Y + (picture.Height - height) / 2, width, height));
            }
            else
            {
                TextRenderer.DrawText(e.Graphics, "正在准备预览", Font, picture, StudioStyle.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            var name = new Rectangle(inset, picture.Bottom + 2, picture.Width, LogicalToDeviceUnits(20));
            TextRenderer.DrawText(e.Graphics, title, Font, name, StudioStyle.Text,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
            if (details.Length > 0)
                TextRenderer.DrawText(e.Graphics, details, Font, name with { Y = name.Bottom }, StudioStyle.Muted,
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}
