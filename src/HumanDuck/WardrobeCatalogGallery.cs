using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed record WardrobeCatalogEntry(string Key, WardrobeSlot Slot, string Name, string Description,
    WardrobeChoice? Item = null, WardrobeOutfitPreset? Outfit = null, bool IsNativeOutfit = false)
{
    internal bool IsOutfit => Outfit is not null || IsNativeOutfit;

    internal static WardrobeCatalogEntry Builtin(WardrobeSlot slot, WardrobePreset preset) =>
        new($"{slot.ToString().ToLowerInvariant()}-{preset.Id}", slot, preset.Name, preset.Description, preset.Choice);

    internal static WardrobeCatalogEntry Set(WardrobeOutfitPreset outfit) =>
        new($"outfit-{outfit.TopStyle}-{outfit.BottomStyle}", WardrobeSlot.Top, outfit.Name, "同时穿戴上装与下装", Outfit: outfit);

    internal static WardrobeCatalogEntry Native(UnrealOutfitAsset outfit)
    {
        string path = outfit.Palette?.WardrobeItem ?? outfit.Asset;
        string name = path[(path.LastIndexOf('.') + 1)..];
        string kind = outfit.AuthoredCloth ? "UE 布料" : "UE 套装";
        return new("native-outfit", WardrobeSlot.Top, name, $"{kind} · {outfit.Asset}", IsNativeOutfit: true);
    }

    internal (WardrobeSlot Slot, WardrobeChoice Choice)[] Pieces() => Item is { } item ? [(Slot, item)] :
    [
        (WardrobeSlot.Top, WardrobeCatalog.For(WardrobeSlot.Top).Single(preset => preset.Id == Outfit!.TopStyle).Choice),
        (WardrobeSlot.Bottom, WardrobeCatalog.For(WardrobeSlot.Bottom).Single(preset => preset.Id == Outfit!.BottomStyle).Choice)
    ];
}

internal sealed class WardrobeCatalogGallery : TableLayoutPanel
{
    private static readonly (string Key, string Caption)[] Categories =
    [
        ("Hair", "头发"), ("Eyebrows", "眉毛"), ("Beard", "胡须"), ("PeachFuzz", "毳毛"),
        ("Top", "上装"), ("Bottom", "下装"), ("Outfits", "套装服装")
    ];

    private readonly Dictionary<string, (StudioDisclosure Header, TableLayoutPanel Cards)> groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bitmap?> thumbnails = new(StringComparer.Ordinal);
    private readonly HashSet<string> expanded = new(StringComparer.Ordinal);
    private sealed record NativeThumbnailKey(string Digest, NativeOutfitPreviewCaseId Case, Vector4[] Tints);
    private NativeThumbnailKey? nativeThumbnailKey;
    private CancellationTokenSource? nativeThumbnailCancellation;
    private Bitmap? nativeThumbnail;

    internal event Action<WardrobeCatalogEntry>? Selected, Activated;
    internal event Action<WardrobeSlot>? CategorySelected;

    internal WardrobeCatalogGallery()
    {
        Name = "wardrobeCatalog";
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 1;
        Dock = DockStyle.Top;
        ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var (key, caption) in Categories)
        {
            var header = new StudioDisclosure(caption) { Name = "wardrobeGroup" + key, Margin = new Padding(0, 2, 0, 2) };
            header.Click += (_, _) =>
            {
                bool open = groups[key].Cards.Visible;
                if (open)
                    expanded.Remove(key);
                else
                    expanded.Add(key);
                SetExpanded(key, open: !open);
                if (!open)
                    CategorySelected?.Invoke(key == "Outfits" ? WardrobeSlot.Top : Enum.Parse<WardrobeSlot>(key));
            };
            var cards = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
                ColumnCount = 3, Margin = new(0, 0, 0, 3)
            };
            for (int i = 0; i < cards.ColumnCount; i++)
                cards.ColumnStyles.Add(new(SizeType.Percent, 100f / cards.ColumnCount));
            groups.Add(key, (header, cards));
            Controls.Add(header, 0, RowCount++);
            Controls.Add(cards, 0, RowCount++);
        }
    }

    internal void Reset(WardrobeSlot slot)
    {
        expanded.Clear();
        expanded.Add(slot.ToString());
    }

    internal void Open(WardrobeSlot slot)
    {
        string key = slot.ToString();
        expanded.Add(key);
        SetExpanded(key, open: true);
    }

    internal Control? OpenOutfits()
    {
        const string key = "Outfits";
        expanded.Add(key);
        SetExpanded(key, open: true);
        return groups[key].Cards.Controls.OfType<Card>().FirstOrDefault();
    }

    internal void Display(IEnumerable<WardrobeCatalogEntry> entries, string query)
    {
        string search = query.Trim();
        var visible = entries.Where(entry => entry.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
            entry.Description.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        SuspendLayout();
        try
        {
            foreach (var (key, (header, cards)) in groups)
            {
                cards.SuspendLayout();
                try
                {
                    foreach (Control old in cards.Controls.Cast<Control>().ToArray())
                        old.Dispose();
                    cards.RowStyles.Clear();
                    var matches = visible.Where(entry => (entry.IsOutfit ? "Outfits" : entry.Slot.ToString()) == key).ToArray();
                    cards.RowCount = (matches.Length + cards.ColumnCount - 1) / cards.ColumnCount;
                    for (int row = 0; row < cards.RowCount; row++)
                        cards.RowStyles.Add(new(SizeType.Absolute, LogicalToDeviceUnits(111)));
                    for (int index = 0; index < matches.Length; index++)
                    {
                        var entry = matches[index];
                        var card = new Card(entry, entry.IsNativeOutfit ? nativeThumbnail : Thumbnail(entry.Key))
                        { Dock = DockStyle.Fill, Margin = new(2) };
                        card.Click += (_, _) => Selected?.Invoke(entry);
                        card.Activated += () => Activated?.Invoke(entry);
                        cards.Controls.Add(card, index % cards.ColumnCount, index / cards.ColumnCount);
                    }
                    header.Visible = matches.Length > 0;
                    bool open = expanded.Contains(key) || search.Length > 0;
                    SetExpanded(key, open);
                }
                finally { cards.ResumeLayout(); }
            }
        }
        finally { ResumeLayout(); }
    }

    internal bool Shows(WardrobeCatalogEntry entry) => groups.Values.Any(group =>
        group.Cards.Controls.OfType<Card>().Any(card => card.Entry.Key == entry.Key));

    internal void UpdateCards(WardrobeCatalogEntry? selected, Func<WardrobeCatalogEntry, bool> worn,
        Func<WardrobeCatalogEntry, bool> prepared)
    {
        foreach (var group in groups.Values)
            foreach (var card in group.Cards.Controls.OfType<Card>())
                card.Display(card.Entry.Key == selected?.Key, worn(card.Entry), prepared(card.Entry));
    }

    internal void SetNativeThumbnail(string? digest, NativeOutfitViewportRequest? request)
    {
        if (digest is null || request is null)
        {
            if (nativeThumbnailKey is null)
                return;
            nativeThumbnailKey = null;
            nativeThumbnailCancellation?.Cancel();
            nativeThumbnailCancellation = null;
            ReplaceNativeThumbnail(null);
            return;
        }
        if (nativeThumbnailKey is { } key && key.Digest == digest && key.Case == request.Mesh.Source.Id &&
            key.Tints.AsSpan().SequenceEqual(request.Tints))
            return;

        nativeThumbnailCancellation?.Cancel();
        nativeThumbnailKey = new(digest, request.Mesh.Source.Id, request.Tints);
        ReplaceNativeThumbnail(null);
        var current = new CancellationTokenSource();
        nativeThumbnailCancellation = current;
        _ = CreateNativeThumbnailAsync(request, current);
    }

    private async Task CreateNativeThumbnailAsync(NativeOutfitViewportRequest request, CancellationTokenSource current)
    {
        Bitmap? image = null;
        try
        {
            image = await Task.Run(() => NativeOutfitThumbnail.Render(request, current.Token, out _), current.Token);
            if (ReferenceEquals(nativeThumbnailCancellation, current) && !current.IsCancellationRequested)
            {
                ReplaceNativeThumbnail(image);
                image = null;
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) when (error is ExternalException or ArgumentException) { }
        finally
        {
            image?.Dispose();
            if (ReferenceEquals(nativeThumbnailCancellation, current))
                nativeThumbnailCancellation = null;
            current.Dispose();
        }
    }

    private void ReplaceNativeThumbnail(Bitmap? image)
    {
        var previous = nativeThumbnail;
        nativeThumbnail = image;
        foreach (var card in groups["Outfits"].Cards.Controls.OfType<Card>())
            if (card.Entry.IsNativeOutfit)
                card.SetThumbnail(image);
        previous?.Dispose();
    }

    private void SetExpanded(string key, bool open)
    {
        var (header, cards) = groups[key];
        header.Expanded = open;
        cards.Visible = open && cards.Controls.Count > 0;
    }

    private Bitmap? Thumbnail(string key)
    {
        if (thumbnails.TryGetValue(key, out var image))
            return image;
        using var stream = typeof(WardrobeCatalogGallery).Assembly.GetManifestResourceStream($"HumanDuck.WardrobeThumbnails.{key}.png");
        if (stream is not null)
        {
            using var original = new Bitmap(stream);
            image = new Bitmap(original);
        }
        thumbnails.Add(key, image);
        return image;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SetNativeThumbnail(null, null);
            foreach (var image in thumbnails.Values)
                image?.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class Card : Button
    {
        private const int LeftButtonDoubleClick = 0x0203, DoubleClickClassStyle = 0x0008;
        private Bitmap? thumbnail;
        private bool selected, worn, prepared;
        internal WardrobeCatalogEntry Entry { get; }
        internal event Action? Activated;

        internal Card(WardrobeCatalogEntry entry, Bitmap? thumbnail)
        {
            Entry = entry;
            this.thumbnail = thumbnail;
            Name = "wardrobeCard-" + entry.Key;
            Text = AccessibleName = entry.Name;
            TabStop = true;
            FlatStyle = FlatStyle.Flat;
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        internal void Display(bool selected, bool worn, bool prepared)
        {
            this.selected = selected;
            this.worn = worn;
            this.prepared = prepared;
            AccessibleDescription = $"{Entry.Description} · {(selected ? "已选中" : "可选")} · " +
                (worn ? "已穿戴" : prepared ? "已准备" : "待穿戴");
            Invalidate();
        }

        internal void SetThumbnail(Bitmap? value)
        {
            if (ReferenceEquals(thumbnail, value))
                return;
            thumbnail = value;
            Invalidate();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ClassStyle |= DoubleClickClassStyle;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (Enabled && message.Msg == LeftButtonDoubleClick)
            {
                Activated?.Invoke();
                return;
            }
            base.WndProc(ref message);
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (Enabled && keyData == Keys.Enter)
            {
                Activated?.Invoke();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var bounds = ClientRectangle;
            if (bounds.Width < 8 || bounds.Height < 24)
                return;
            e.Graphics.Clear(Parent?.BackColor ?? StudioStyle.Surface);
            int radius = LogicalToDeviceUnits(6);
            StudioStyle.PaintTile(e.Graphics, bounds, selected ? StudioStyle.Selected : StudioStyle.Raised, Color.Empty, radius);
            int captionHeight = LogicalToDeviceUnits(24);
            var visual = new Rectangle(4, 4, bounds.Width - 8, Math.Max(1, bounds.Height - captionHeight - 4));
            StudioStyle.PaintTile(e.Graphics, visual, StudioStyle.Canvas, Color.Empty, radius);
            if (thumbnail is not null)
            {
                int side = Math.Min(visual.Width, visual.Height);
                e.Graphics.DrawImage(thumbnail, new Rectangle(visual.X + (visual.Width - side) / 2,
                    visual.Y + (visual.Height - side) / 2, side, side));
            }
            else
            {
                string fallback = Entry.IsNativeOutfit ? "UE 服装" : Entry.Item?.Local is not null ? "本地 GLB" : Entry.IsOutfit ? "套装" : "本地款式";
                TextRenderer.DrawText(e.Graphics, fallback, Font, visual, StudioStyle.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            if (worn || prepared)
            {
                string state = worn ? "✓ 穿戴" : "已准备";
                var badge = new Rectangle(visual.X + 2, visual.Bottom - LogicalToDeviceUnits(20),
                    Math.Min(visual.Width - 2, LogicalToDeviceUnits(60)), LogicalToDeviceUnits(19));
                StudioStyle.PaintTile(e.Graphics, badge, StudioStyle.Selected, Color.Empty, LogicalToDeviceUnits(4));
                TextRenderer.DrawText(e.Graphics, state, Font, badge, StudioStyle.Accent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            TextRenderer.DrawText(e.Graphics, Entry.Name, Font,
                new Rectangle(5, bounds.Bottom - captionHeight, bounds.Width - 10, captionHeight),
                selected ? StudioStyle.Accent : StudioStyle.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            StudioStyle.PaintTile(e.Graphics, bounds, Color.Empty,
                Focused ? StudioStyle.Accent : selected ? StudioStyle.SelectedBorder : StudioStyle.Edge, radius);
        }
    }
}
