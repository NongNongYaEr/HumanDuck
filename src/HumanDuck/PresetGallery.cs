using System.Drawing.Drawing2D;

namespace HumanDuck;

internal sealed class PresetGallery : FlowLayoutPanel
{
    private readonly string cardPrefix;
    private readonly bool fusion;
    private readonly PresetHoverPreview hover;
    private readonly ContextMenuStrip organizationMenu;
    private readonly Dictionary<LibraryCharacter, (Bitmap Head, Bitmap Body)> images;
    private readonly Dictionary<LibraryCharacter, bool> cardViews = [];
    private HashSet<Guid> fusionSources = [];
    private bool choosingReplacement;
    private LibraryCharacter[] entries = [];
    private LibraryCharacter[] results = [];
    private IReadOnlyDictionary<Guid, PresetOrganization> organization = new Dictionary<Guid, PresetOrganization>();
    private LibraryCharacter? selection;
    private string query = "";
    private PresetFilter filter = new("");
    private const int PageSize = 48;
    private int page;
    private bool whole, largeCards;

    internal int ResultCount => results.Length;
    internal int Page => page;
    internal int PageCount => Math.Max(1, (results.Length + PageSize - 1) / PageSize);
    internal event Action? ResultsChanged;
    internal event Action? VisiblePresetsChanged;
    internal event Action<LibraryCharacter>? Selected, Activated;
    internal event Action<LibraryCharacter>? AddToFusionRequested;
    internal event Action<LibraryCharacter>? OrganizationRequested, FavoriteRequested;

    internal static DataObject DraggedData(Guid id) => new(DataFormats.UnicodeText, id.ToString("D"));

    internal static Guid? DraggedId(IDataObject? data) =>
        data?.GetData(DataFormats.UnicodeText) is string text && Guid.TryParse(text, out var id) ? id : null;

    internal PresetGallery(string cardPrefix, bool fusion = false,
        Dictionary<LibraryCharacter, (Bitmap Head, Bitmap Body)>? images = null)
    {
        this.cardPrefix = cardPrefix;
        this.fusion = fusion;
        this.images = images ?? [];
        hover = new(ImageFor);
        organizationMenu = new() { Renderer = StudioStyle.Renderer };
        var organize = new ToolStripMenuItem("分类与标签…") { Name = cardPrefix + "Organize" };
        var favorite = new ToolStripMenuItem("收藏") { Name = cardPrefix + "Favorite" };
        organizationMenu.Items.AddRange([organize, favorite]);
        organizationMenu.Opening += (_, e) =>
        {
            hover.Hide();
            if (organizationMenu.SourceControl is not PresetGalleryCard { Entry: { } entry })
            {
                e.Cancel = true;
                return;
            }
            favorite.Text = Metadata(entry).Favorite ? "取消收藏" : "收藏";
        };
        organize.Click += (_, _) =>
        {
            if (organizationMenu.SourceControl is PresetGalleryCard { Entry: { } entry })
                OrganizationRequested?.Invoke(entry);
        };
        favorite.Click += (_, _) =>
        {
            if (organizationMenu.SourceControl is PresetGalleryCard { Entry: { } entry })
                FavoriteRequested?.Invoke(entry);
        };
        Dock = DockStyle.Fill;
        AutoScroll = true;
        Height = 154;
        BackColor = StudioStyle.Surface;
        Padding = new Padding(1);
        Margin = Padding.Empty;
        Resize += (_, _) => ResizeCards();
        DpiChangedAfterParent += (_, _) => Populate();
        Scroll += (_, _) => Scrolled();
        MouseWheel += (_, _) => Scrolled();
        VisibleChanged += (_, _) => { if (!Visible) hover.Hide(); };
        EnabledChanged += (_, _) => { if (!Enabled) hover.Hide(); };

        void Scrolled()
        {
            hover.Hide();
            VisiblePresetsChanged?.Invoke();
        }
    }

    internal void SetEntries(LibraryCharacter[] next)
    {
        if (entries.SequenceEqual(next))
            return;
        entries = next;
        if (selection is not null && !next.Contains(selection))
            selection = null;
        foreach (var old in cardViews.Keys.Where(entry => !next.Contains(entry)).ToArray())
            cardViews.Remove(old);
        RefreshResults();
    }

    internal void Search(string text)
    {
        string next = text.Trim();
        if (query == next)
            return;
        query = next;
        RefreshResults(resetPage: true);
    }

    internal void SetOrganization(IReadOnlyDictionary<Guid, PresetOrganization> next)
    {
        organization = next;
        if (filter.Category.Length > 0 && !next.Values.Any(item =>
            item.Category.Equals(filter.Category, StringComparison.CurrentCultureIgnoreCase)))
            filter = new("");
        RefreshResults();
    }

    internal void Filter(PresetFilter next)
    {
        if (filter == next)
            return;
        filter = next;
        RefreshResults(resetPage: true);
    }

    internal void GoToPage(int next)
    {
        int index = Math.Clamp(next, 0, PageCount - 1);
        if (index == page)
            return;
        page = index;
        Populate();
        ResultsChanged?.Invoke();
    }

    internal PresetOrganization Metadata(LibraryCharacter entry) =>
        organization.GetValueOrDefault(entry.Id, PresetOrganization.Empty);

    internal bool HasResult(LibraryCharacter entry) => results.Contains(entry);

    internal void ShowFusionSources(IEnumerable<LibraryCharacter> sources)
    {
        fusionSources = sources.Select(entry => entry.Id).ToHashSet();
        RefreshFusionButtons();
    }

    internal void ShowReplacement(bool replacing)
    {
        if (choosingReplacement == replacing)
            return;
        choosingReplacement = replacing;
        RefreshFusionButtons();
    }

    private void RefreshFusionButtons()
    {
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            card.MarkFusionSource(card.Entry is { } entry && fusionSources.Contains(entry.Id), choosingReplacement);
    }

    private void RefreshResults(bool resetPage = false)
    {
        results = entries.Where(entry => filter.Accepts(Metadata(entry)) && Metadata(entry).Matches(entry.Name, query)).ToArray();
        page = resetPage ? 0 : Math.Min(page, PageCount - 1);
        Populate();
        ResultsChanged?.Invoke();
    }

    internal void ShowSelection(LibraryCharacter? entry)
    {
        selection = entry;
        foreach (var card in Controls.OfType<PresetGalleryCard>())
        {
            bool selected = card.Entry == selection;
            if (card.Selected == selected) continue;
            card.Selected = selected;
            card.Invalidate();
        }
    }

    internal void ShowFraming(bool body)
    {
        whole = body;
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            card.RefreshFraming();
    }

    internal void SetDefaultBodyView(bool body)
    {
        whole = body;
        cardViews.Clear();
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            card.ResetFraming();
    }

    internal void SetLargeCards(bool enabled)
    {
        if (largeCards == enabled) return;
        largeCards = enabled;
        ResizeCards();
    }

    internal IEnumerable<LibraryCharacter> WantedImages()
    {
        if (hover.Entry is { } underMouse)
            yield return underMouse;
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            if (card.Bottom > 0 && card.Top < ClientSize.Height && card.Entry != hover.Entry)
                yield return card.Entry!;
    }

    internal bool HasImage(LibraryCharacter entry) => images.ContainsKey(entry);

    internal void SetImage(LibraryCharacter entry, FusionPresetImages source,
        IEnumerable<LibraryCharacter>? retain = null)
    {
        if (HasImage(entry))
            return;
        using var head = new MemoryStream(source.Head);
        using var body = new MemoryStream(source.Body);
        using var headBitmap = new Bitmap(head);
        using var bodyBitmap = new Bitmap(body);
        images.Add(entry, (new Bitmap(headBitmap), new Bitmap(bodyBitmap)));
        LibraryCharacter? evicted = null;
        if (images.Count > 28)
        {
            var visible = (retain ?? WantedImages()).ToHashSet();
            if (images.Keys.FirstOrDefault(key => !visible.Contains(key)) is { } expired)
            {
                DisposeImage(images[expired]);
                images.Remove(expired);
                evicted = expired;
            }
        }
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            if (card.Entry == entry || (evicted is not null && card.Entry == evicted))
                card.Invalidate();
        hover.ImageReady(entry);
    }

    internal void Clear()
    {
        query = "";
        selection = null;
        cardViews.Clear();
        SetEntries([]);
        ClearImages();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            hover.Dispose();
            organizationMenu.Dispose();
            ClearImages();
        }
        base.Dispose(disposing);
    }

    private void ClearImages()
    {
        foreach (var pair in images.Values)
            DisposeImage(pair);
        images.Clear();
    }

    private static void DisposeImage((Bitmap Head, Bitmap Body) pair)
    {
        pair.Head.Dispose();
        pair.Body.Dispose();
    }

    private Bitmap? ImageFor(LibraryCharacter entry, bool body) =>
        images.TryGetValue(entry, out var pair) ? (body ? pair.Body : pair.Head) : null;

    private void Populate()
    {
        hover.Hide();
        SuspendLayout();
        foreach (Control old in Controls.Cast<Control>().ToArray())
            old.Dispose();
        foreach (var entry in results.Skip(page * PageSize).Take(PageSize))
        {
            var metadata = Metadata(entry);
            var card = new PresetGalleryCard(ImageFor, () => whole, draggable: fusion, activate: !fusion)
            {
                Entry = entry, Text = entry.Name, AccessibleName = entry.Name, Selected = entry == selection,
                Name = $"{cardPrefix}{entry.Id:N}", Margin = new Padding(2), ContextMenuStrip = organizationMenu,
                Favorite = metadata.Favorite
            };
            bool? body = cardViews.TryGetValue(entry, out bool saved) ? saved : null;
            card.AddFramingSwitch(body, view => cardViews[entry] = view);
            if (fusion)
                card.AddFusionButton(fusionSources.Contains(entry.Id), choosingReplacement, () =>
                {
                    hover.Hide();
                    AddToFusionRequested?.Invoke(entry);
                });
            card.Click += (_, _) => Choose(entry);
            card.Enter += (_, _) =>
            {
                ScrollControlIntoView(card);
                for (Control? parent = Parent; parent is not null; parent = parent.Parent)
                    if (parent is BodyParameterScroller scroller)
                        scroller.Reveal(card);
                VisiblePresetsChanged?.Invoke();
            };
            card.MouseEnter += (_, _) =>
            {
                hover.Schedule(card, metadata);
                VisiblePresetsChanged?.Invoke();
            };
            card.MouseLeave += (_, _) => hover.Hide(card);
            card.MouseDown += (_, _) => hover.Hide();
            card.LostFocus += (_, _) => hover.Hide(card);
            card.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Space && e.Modifiers == Keys.None)
                {
                    hover.PreviewFromKeyboard(card, metadata);
                    e.SuppressKeyPress = true;
                    VisiblePresetsChanged?.Invoke();
                }
                else if (e.KeyCode == Keys.Escape && hover.Entry is not null)
                {
                    hover.Hide();
                    e.SuppressKeyPress = true;
                }
            };
            card.ActivateRequested += () =>
            {
                if (fusion)
                    ShowSelection(entry);
                else if (selection != entry)
                    Choose(entry);
                Activated?.Invoke(entry);
            };
            Controls.Add(card);
        }
        if (fusion)
            Height = LogicalToDeviceUnits(Controls.Count > 3 ? 174 : Controls.Count > 0 ? 89 : 6);
        ResumeLayout();
        AutoScrollPosition = Point.Empty;
        if (!fusion)
        {
            AccessibleDescription = results.Length == 0 ? EmptyTitle : null;
            Invalidate();
        }
        ResizeCards();
    }

    private void Choose(LibraryCharacter entry)
    {
        if (!fusion)
            ShowSelection(entry);
        Selected?.Invoke(entry);
    }

    internal bool FocusFirstCard()
    {
        if (Controls.OfType<PresetGalleryCard>().FirstOrDefault() is not { Entry: { } entry } first || !first.Focus())
            return false;
        if (fusion) ShowSelection(entry);
        else Choose(entry);
        return true;
    }

    internal void Navigate(PresetGalleryCard current, Keys direction)
    {
        var cards = Controls.OfType<PresetGalleryCard>().ToArray();
        int index = Array.IndexOf(cards, current);
        if (index < 0)
            return;
        int columns = cards.TakeWhile(card => card.Top == cards[0].Top).Count();
        int next = direction switch
        {
            Keys.Left => index - 1,
            Keys.Right => index + 1,
            Keys.Up => index - columns,
            Keys.Down when index / columns < (cards.Length - 1) / columns => Math.Min(index + columns, cards.Length - 1),
            _ => -1
        };
        if (next < 0 || next >= cards.Length || cards[next].Entry is not { } entry)
            return;
        var target = cards[next];
        ScrollControlIntoView(target);
        target.Focus();
        if (fusion)
            ShowSelection(entry);
        else
            Choose(entry);
    }

    private string EmptyTitle => entries.Length == 0 ? "人物库为空" : "没有匹配的预设";

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (fusion || results.Length != 0 || ClientSize.Height < LogicalToDeviceUnits(68)) return;
        int D(int n) => LogicalToDeviceUnits(n);
        int line = Font.Height + D(4), icon = D(22);
        int top = Math.Max(D(6), (ClientSize.Height - icon - line * 2 - D(6)) / 2);
        var accent = SystemInformation.HighContrast ? SystemColors.WindowText : StudioStyle.Muted;
        StudioIcons.Draw(e.Graphics, entries.Length == 0 ? StudioIcon.Library : StudioIcon.Search,
            new Rectangle((Width - icon) / 2, top, icon, icon), accent);
        var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        var rect = new Rectangle(D(6), top + icon + D(6), Math.Max(1, ClientSize.Width - D(12)), line);
        TextRenderer.DrawText(e.Graphics, EmptyTitle, Font, rect, ForeColor, flags);
        rect.Y += line;
        string help = entries.Length == 0 ? "导入人物包，或将当前人物存为预设" : "试试其他搜索词，或调整筛选条件";
        TextRenderer.DrawText(e.Graphics, help, Font, rect, accent, flags);
    }

    private void ResizeCards()
    {
        int columns = largeCards ? 2 : 3;
        int available = Math.Max(1, Width - SystemInformation.VerticalScrollBarWidth - LogicalToDeviceUnits(16));
        if (!fusion)
        {
            int fit = Math.Max(1, available / LogicalToDeviceUnits(largeCards ? 145 : 95));
            columns = Math.Clamp(Math.Min(fit, Controls.Count), 1, columns);
        }
        int width = Math.Max(1, available / columns);
        if (!fusion) width = Math.Min(width, LogicalToDeviceUnits(largeCards ? 235 : 188));
        int height = fusion ? LogicalToDeviceUnits(83) : Math.Clamp(width, LogicalToDeviceUnits(largeCards ? 158 : 112),
            LogicalToDeviceUnits(largeCards ? 212 : 172));
        SuspendLayout();
        foreach (var card in Controls.OfType<PresetGalleryCard>())
            card.SetTileSize(width, height);
        ResumeLayout();
        VisiblePresetsChanged?.Invoke();
    }
}

internal sealed class PresetGalleryCard : Button
{
    private const int LeftButtonDoubleClick = 0x0203;
    private const int DoubleClickClassStyle = 0x0008;
    private const int SingleLineCaption = 19;
    private readonly Func<LibraryCharacter, bool, Bitmap?> imageFor;
    private readonly Func<bool> defaultBody;
    private readonly bool draggable, activate;
    private int baseTileHeight;
    private Rectangle dragThreshold;
    private bool dragging;
    private bool? bodyOverride;
    private Button? framingSwitch, addFusion;
    internal LibraryCharacter? Entry;
    internal bool Selected;
    internal bool Favorite;
    internal bool ShowsBody => bodyOverride ?? defaultBody();
    internal event Action? ActivateRequested;

    internal PresetGalleryCard(Func<LibraryCharacter, bool, Bitmap?> imageFor, Func<bool> defaultBody,
        bool draggable = false, bool activate = false)
    {
        this.imageFor = imageFor;
        this.defaultBody = defaultBody;
        this.draggable = draggable;
        this.activate = activate;
        FlatStyle = FlatStyle.Flat;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            if (activate)
                parameters.ClassStyle |= DoubleClickClassStyle;
            return parameters;
        }
    }

    internal void AddFramingSwitch(bool? initial, Action<bool> changed)
    {
        bodyOverride = initial;
        var toggle = framingSwitch = new FramingButton();
        toggle.Name = Name + "View";
        toggle.AutoSize = false;
        toggle.Padding = Padding.Empty;
        toggle.Margin = Padding.Empty;
        toggle.Click += (_, _) =>
        {
            bool next = !ShowsBody;
            bodyOverride = next;
            RefreshFraming();
            changed(next);
        };
        Controls.Add(toggle);
        LayoutCardButtons();
        RefreshFraming();
    }

    internal void RefreshFraming()
    {
        if (framingSwitch is { } toggle)
        {
            bool body = ShowsBody;
            ((FramingButton)toggle).Icon = body ? StudioIcon.Portrait : StudioIcon.Body;
            toggle.Text = body ? "头" : "身";
            toggle.Invalidate();
            toggle.AccessibleName = body ? "切换为头像缩略图" : "切换为整身缩略图";
        }
        Invalidate();
    }

    internal void AddFusionButton(bool added, bool replacing, Action add)
    {
        var button = addFusion = StudioStyle.Button("＋", primary: true);
        button.Name = $"fusionPresetAdd_{Entry!.Id:N}";
        button.AutoSize = false;
        button.Padding = button.Margin = Padding.Empty;
        button.Click += (_, _) => add();
        Controls.Add(button);
        MarkFusionSource(added, replacing);
        LayoutCardButtons();
    }

    internal void MarkFusionSource(bool added, bool replacing)
    {
        if (addFusion is not { } button)
            return;
        button.Enabled = !added;
        button.Text = added ? "✓" : replacing ? "换" : "＋";
        button.AccessibleName = $"{(added ? "已加入融合" : replacing ? "替换为" : "加入融合")} · {Entry?.Name}";
    }

    internal void ResetFraming()
    {
        bodyOverride = null;
        RefreshFraming();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutCardButtons();
    }

    internal void SetTileSize(int width, int height)
    {
        baseTileHeight = height;
        Size = new(width, TileHeight);
    }

    private int TileHeight => baseTileHeight + CaptionHeight - LogicalToDeviceUnits(SingleLineCaption);
    private int CaptionHeight => activate
        ? Math.Max(LogicalToDeviceUnits(34), 2 * Font.Height + LogicalToDeviceUnits(8))
        : LogicalToDeviceUnits(SingleLineCaption);

    private Rectangle CaptionTextBounds
    {
        get
        {
            int left = LogicalToDeviceUnits(6), top = LogicalToDeviceUnits(4);
            return new(left, Height - CaptionHeight + top, Math.Max(0, Width - 2 * left), CaptionHeight - 2 * top);
        }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (activate && baseTileHeight > 0)
            Height = TileHeight;
    }

    private static StringFormat CaptionFormat() => new() { FormatFlags = StringFormatFlags.LineLimit,
        Trimming = StringTrimming.EllipsisCharacter };

    private void LayoutCardButtons()
    {
        int side = LogicalToDeviceUnits(22);
        int inset = LogicalToDeviceUnits(4);
        if (framingSwitch is { } toggle)
            toggle.Bounds = new Rectangle(Math.Max(1, Width - side - inset), inset, side, side);
        if (addFusion is { } add)
            add.Bounds = new Rectangle(inset, inset, side, side);
    }

    protected override void WndProc(ref Message message)
    {
        if (activate && Enabled && message.Msg == LeftButtonDoubleClick)
        {
            ActivateRequested?.Invoke();
            return;
        }
        base.WndProc(ref message);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if ((activate || addFusion is not null) && Enabled && keyData == Keys.Enter)
        {
            ActivateRequested?.Invoke();
            return true;
        }
        if (Enabled && Parent is PresetGallery gallery && keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
        {
            gallery.Navigate(this, keyData);
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    private sealed class FramingButton() : StudioGlyphButton(StudioIcon.Body)
    {
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (Enabled && keyData == Keys.Enter)
            {
                PerformClick();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        dragging = false;
        var distance = SystemInformation.DragSize;
        dragThreshold = new Rectangle(e.X - distance.Width / 2, e.Y - distance.Height / 2, distance.Width, distance.Height);
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (draggable && Entry is { } entry && e.Button == MouseButtons.Left && !dragging && !dragThreshold.Contains(e.Location))
        {
            dragging = true;
            DoDragDrop(PresetGallery.DraggedData(entry.Id), DragDropEffects.Copy);
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => dragging = false);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        if (!dragging)
            base.OnClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? StudioStyle.Surface);
        if (Width < 4 || Height < 4)
            return;
        var frame = Rectangle.Inflate(ClientRectangle, -1, -1);
        int radius = LogicalToDeviceUnits(6);
        var state = g.Save();
        using var clip = StudioStyle.RoundPath(frame, radius);
        g.SetClip(clip, CombineMode.Intersect);
        using var surface = new SolidBrush(Selected ? StudioStyle.Selected : StudioStyle.InputFill);
        g.FillRectangle(surface, frame);
        int caption = CaptionHeight;
        int pictureHeight = Math.Max(0, Height - caption - 2);
        if (Entry is { } entry && pictureHeight > 0 && Width > 2 && imageFor(entry, ShowsBody) is { } image)
        {
            float scale = Math.Min((Width - 2f) / image.Width, (float)pictureHeight / image.Height);
            int w = (int)(image.Width * scale), h = (int)(image.Height * scale);
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(image, (Width - w) / 2, (pictureHeight - h) / 2 + 1, w, h);
        }
        else if (Entry is not null)
        {
            int side = Math.Min(Math.Min(Width, pictureHeight) - 8, LogicalToDeviceUnits(38));
            if (side > 4)
            {
                var badge = new Rectangle((Width - side) / 2, (pictureHeight - side) / 2, side, side);
                StudioStyle.PaintTile(g, badge, StudioStyle.Raised, StudioStyle.Border, side / 2);
                StudioIcons.Draw(g, ShowsBody ? StudioIcon.Body : StudioIcon.Portrait, Rectangle.Inflate(badge, -side / 5, -side / 5),
                    StudioStyle.Muted);
            }
        }
        else
            TextRenderer.DrawText(g, "＋", Font, new Rectangle(0, 0, Width, pictureHeight),
                StudioStyle.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Favorite)
            TextRenderer.DrawText(g, "★", Font, new Point(LogicalToDeviceUnits(addFusion is null ? 5 : 28), LogicalToDeviceUnits(3)),
                StudioStyle.Accent, TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        using (var band = new SolidBrush(Selected ? StudioStyle.Selected : StudioStyle.Raised))
            g.FillRectangle(band, 1, Height - caption, Math.Max(0, Width - 2), caption - 1);
        if (Selected)
        {
            using var stripe = new SolidBrush(StudioStyle.Accent);
            g.FillRectangle(stripe, 1, Height - caption, LogicalToDeviceUnits(3), caption - 1);
        }
        if (activate)
        {
            using var format = CaptionFormat();
            using var ink = new SolidBrush(Selected ? StudioStyle.Accent : StudioStyle.Text);
            g.DrawString(Text, Font, ink, CaptionTextBounds, format);
        }
        g.Restore(state);
        StudioStyle.PaintTile(g, frame, Color.Empty, Focused && ShowFocusCues ? StudioStyle.Accent : Selected ? StudioStyle.SelectedBorder :
            ClientRectangle.Contains(PointToClient(Cursor.Position)) ? StudioStyle.Border : StudioStyle.Edge, radius);
        if (!activate)
            TextRenderer.DrawText(g, Text, Font, new Rectangle(3, Height - caption, Math.Max(0, Width - 6), caption - 2),
                StudioStyle.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -3, -3));
    }
}
