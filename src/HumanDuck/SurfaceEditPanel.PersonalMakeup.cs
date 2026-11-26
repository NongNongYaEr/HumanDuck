using System.Numerics;
using static HumanDuck.MaterialPanelControls;

namespace HumanDuck;

internal sealed partial class SurfaceEditPanel
{
    internal PersonalMakeupLibrary? PresetLibrary { get; set; }
    internal event Action<PersonalMakeupPreset>? TryPreset;
    internal event Action<bool>? ComparePreset;
    private Action? loadPresetList;
    private Action? resetPresetForm;
    internal Action? ClearTrialNotice { get; private set; }
    private readonly Button comparePreset = StudioStyle.Button("按住对比");

    internal void SetCompareEnabled(bool enabled) => SkinShelf.Compare.Enabled = comparePreset.Enabled = enabled;

    private Action WireCompare(Button button)
    {
        button.AccessibleDescription = "按住鼠标或空格查看试用前的人物，松开回到当前效果。";
        bool comparing = false;
        void Compare(bool on)
        {
            if (comparing == on) return;
            comparing = on;
            button.Text = on ? "查看原貌中" : "按住对比";
            ComparePreset?.Invoke(on);
        }
        button.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) Compare(true); };
        button.MouseUp += (_, _) => Compare(false);
        button.MouseCaptureChanged += (_, _) => { if (!button.Capture) Compare(false); };
        button.KeyDown += (_, e) => { if (e.KeyCode == Keys.Space) { e.Handled = true; Compare(true); } };
        button.KeyUp += (_, e) => { if (e.KeyCode == Keys.Space) { e.Handled = true; Compare(false); } };
        button.LostFocus += (_, _) => Compare(false);
        button.VisibleChanged += (_, _) => { if (!button.Visible) Compare(false); };
        return () => Compare(false);
    }

    private Control PersonalMakeupPanel()
    {
        var search = PresetText("personalMakeupSearch", "搜索名称或图层");
        var name = PresetText("personalMakeupName", "给这套妆容起个名字");
        var onlyStars = BodyParameterStyle.Toggle("只看收藏", "personalMakeupOnlyStars");
        var openSave = StudioStyle.Button("存为预设…");
        openSave.Name = "personalMakeupOpenSave";
        var star = StudioStyle.Button("收藏");
        star.Name = "personalMakeupStar";
        var use = StudioStyle.Button("试用");
        use.Name = "personalMakeupTry";
        comparePreset.Name = "personalMakeupCompare";
        var releaseCompare = WireCompare(comparePreset);

        var parts = PersonalMakeupPreset.Layers.Select(l => (l.Part, Toggle: BodyParameterStyle.Toggle(l.Title,
            "personalMakeupPart" + l.Part, true))).ToArray();
        var save = StudioStyle.Button("保存预设", primary: true);
        save.Name = "personalMakeupSave";
        var close = StudioStyle.Button("取消保存");
        var form = Stack(Property("名称", name, captionWidth: 40), Row(parts.Select(p => (Control)p.Toggle).ToArray()), Row(save, close));
        form.Padding = new(5);
        form.BackColor = StudioStyle.Raised;
        form.Visible = false;
        MakeupParts Included() => parts.Where(p => p.Toggle.Checked).Aggregate(MakeupParts.None, (all, p) => all | p.Part);
        bool reading = false;
        void ValidateSave() => save.Enabled = !reading && !string.IsNullOrWhiteSpace(name.Text) && Included() != MakeupParts.None;
        name.TextChanged += (_, _) => ValidateSave();
        foreach (var part in parts) part.Toggle.CheckedChanged += (_, _) => ValidateSave();
        openSave.Click += (_, _) => { form.Visible = true; ValidateSave(); name.Focus(); };
        close.Click += (_, _) => { form.Visible = false; openSave.Focus(); };

        var list = new ListBox { Name = "personalMakeupList", AccessibleName = "个人妆容，点选试用",
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 46, Height = 140, IntegralHeight = false,
            BorderStyle = BorderStyle.FixedSingle, BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text };
        var empty = StudioStyle.Label("", StudioStyle.Muted);
        empty.Padding = new(4);
        var feedback = StudioStyle.Label("", StudioStyle.Accent);
        feedback.Name = "personalMakeupFeedback";
        feedback.AutoSize = false;
        feedback.AutoEllipsis = true;
        feedback.Height = 22;
        var thumbnails = new Dictionary<Guid, Bitmap>();
        void ClearImages() { foreach (var image in thumbnails.Values) image.Dispose(); thumbnails.Clear(); }
        list.Disposed += (_, _) => ClearImages();
        list.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var preset = (PersonalMakeupPreset)list.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using var fill = new SolidBrush(selected ? StudioStyle.Hover : StudioStyle.InputFill);
            e.Graphics.FillRectangle(fill, e.Bounds);
            if (!thumbnails.TryGetValue(preset.Id, out var image))
            {
                if (thumbnails.Count >= 64) ClearImages();
                thumbnails[preset.Id] = image = PresetSample(preset);
            }
            int y = e.Bounds.Top;
            e.Graphics.DrawImage(image, 4, y + 3, 58, e.Bounds.Height - 6);
            int w = Math.Max(1, e.Bounds.Width - 77);
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            TextRenderer.DrawText(e.Graphics, (preset.Favorite ? "★ " : "") + preset.Name, list.Font,
                new Rectangle(70, y + 4, w, 19), selected ? StudioStyle.Accent : StudioStyle.Text, flags);
            TextRenderer.DrawText(e.Graphics, preset.LayerNames, list.Font, new Rectangle(70, y + 23, w, 18),
                StudioStyle.Muted, flags);
            e.DrawFocusRectangle();
        };

        IReadOnlyList<PersonalMakeupPreset> all = [];
        void Message(string message, bool error = false)
        {
            feedback.Tag = null;
            feedback.ForeColor = error ? StudioStyle.Second : StudioStyle.Accent;
            feedback.Text = message;
            feedback.Visible = message.Length > 0;
        }
        ClearTrialNotice = () => { if (feedback.Tag is PersonalMakeupPreset) Message(""); };
        void UpdateActions()
        {
            var selected = list.SelectedItem as PersonalMakeupPreset;
            star.Enabled = use.Enabled = !reading && selected is not null;
            star.Text = selected?.Favorite == true ? "取消收藏" : "收藏";
        }
        void Filter(Guid? preferred = null)
        {
            var id = preferred ?? (list.SelectedItem as PersonalMakeupPreset)?.Id;
            string query = search.Text.Trim();
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var p in all.Where(p => (!onlyStars.Checked || p.Favorite) &&
                    (p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || p.LayerNames.Contains(query, StringComparison.OrdinalIgnoreCase))))
                {
                    int index = list.Items.Add(p);
                    if (p.Id == id) list.SelectedIndex = index;
                }
            }
            finally { list.EndUpdate(); }
            bool hasItems = list.Items.Count > 0;
            list.Visible = hasItems;
            empty.Visible = !hasItems;
            empty.Text = all.Count == 0 ? "保存第一套妆容，即可在其他人物上试用。" : "没有符合筛选条件的妆容。";
            UpdateActions();
        }
        void Run(Action work)
        {
            try { work(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            { Message(e.Message, true); }
        }
        int revision = 0;
        loadPresetList = async () =>
        {
            if (PresetLibrary is not { } library) return;
            int started = ++revision;
            reading = true;
            ValidateSave();
            UpdateActions();
            list.Enabled = false;
            Message("正在读取妆容…");
            try
            {
                var loaded = await Task.Run(() => (Items: library.Read(out int skipped), Skipped: skipped));
                if (started != revision || list.IsDisposed) return;
                all = loaded.Items;
                Filter();
                Message(loaded.Skipped == 0 ? "" : $"有 {loaded.Skipped} 个预设无法读取。", loaded.Skipped > 0);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (started == revision && !list.IsDisposed) Message(e.Message, true);
            }
            finally
            {
                if (started == revision && !list.IsDisposed)
                {
                    reading = false;
                    list.Enabled = true;
                    ValidateSave();
                    UpdateActions();
                }
            }
        };
        resetPresetForm = () =>
        {
            form.Visible = false;
            name.Clear();
            foreach (var part in parts) part.Toggle.Checked = true;
            list.ClearSelected();
            releaseCompare();
        };
        search.TextChanged += (_, _) => Filter();
        onlyStars.CheckedChanged += (_, _) => Filter();
        list.SelectedIndexChanged += (_, _) => UpdateActions();
        void TrySelected()
        {
            if (list.SelectedItem is PersonalMakeupPreset preset)
            {
                TryPreset?.Invoke(preset);
                Message("正在试用「" + preset.Name + "」");
                feedback.Tag = preset;
            }
        }
        list.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left && list.IndexFromPoint(e.Location) >= 0) TrySelected(); };
        list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; TrySelected(); } };
        use.Click += (_, _) => TrySelected();
        star.Click += (_, _) => Run(() =>
        {
            if (list.SelectedItem is not PersonalMakeupPreset p || PresetLibrary is null) return;
            PresetLibrary.SetFavorite(p, !p.Favorite);
            all = all.Select(item => item.Id == p.Id ? item with { Favorite = !p.Favorite } : item).ToArray();
            Filter(p.Id);
            Message(p.Favorite ? "已取消收藏" : "已收藏");
        });
        save.Click += (_, _) => Run(() =>
        {
            if (PresetLibrary is null) return;
            var preset = PersonalMakeupPreset.Capture(name.Text, new(state, mouth), authoredLashes, Included());
            PresetLibrary.Save(preset);
            all = all.Prepend(preset).ToArray();
            search.Clear();
            onlyStars.Checked = false;
            Filter(preset.Id);
            form.Visible = false;
            name.Clear();
            openSave.Focus();
            Message("已保存「" + preset.Name + "」");
        });
        Message("");
        Filter();
        return new MaterialSection("personalMakeupSection", "我的妆容",
            Stack(Row(openSave, onlyStars), form, Property("搜索", search, captionWidth: 40), list, empty,
                Row(use, star, comparePreset), feedback), expanded: true);
    }

    private static TextBox PresetText(string id, string hint) => new() { Name = id, PlaceholderText = hint,
        AccessibleName = hint, MaxLength = 60, BackColor = StudioStyle.InputFill, ForeColor = StudioStyle.Text,
        BorderStyle = BorderStyle.FixedSingle, Margin = new(2, 3, 2, 5) };

    private static Bitmap PresetSample(PersonalMakeupPreset p)
    {
        var result = new Bitmap(72, 48);
        using var g = Graphics.FromImage(result);
        g.Clear(StudioStyle.Raised);
        using var sample = p.Eyes is {} eye ? StyleSample("eyeMakeup", eye.VisibleLayer.Style) :
            p.Lips is {} lip ? StyleSample("lipMakeup", lip.VisibleLayer.Style) :
            p.Blush is {} blush ? StyleSample("blush", blush.VisibleLayer.Style) :
            p.Lashes is {} lash && lash.Enabled && lash.Style != LashStyle.None ? MouthEditPanel.DrawLashSample((int)lash.Style) : null;
        if (sample is not null)
            g.DrawImage(sample, new Rectangle(0, 0, 72, 39));
        var colors = new List<Vector3>();
        foreach (var item in new[] { p.Foundation, p.Eyes, p.Blush, p.Lips })
            if (item is not null) colors.Add(item.VisibleLayer.Style == 0 ? new(.085f) : item.Color);
        if (p.Lashes is {} lashes) colors.Add(lashes.Enabled && lashes.Style != LashStyle.None ? lashes.Dye : new(.085f));
        for (int i = 0; i < colors.Count; i++)
        {
            using var brush = new SolidBrush(DisplayColor(colors[i]));
            int x = 72 * i / colors.Count;
            g.FillRectangle(brush, x, sample is null ? 0 : 40, 72 * (i + 1) / colors.Count - x, sample is null ? 48 : 8);
        }
        return result;
    }
}
