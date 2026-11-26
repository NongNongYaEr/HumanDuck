using System.Numerics;

namespace HumanDuck;

internal enum WardrobeOutfitPreviewState { Unavailable, NotPrepared, Preparing, Ready, Stale }

internal sealed class WardrobeEditPanel : UserControl
{
    private readonly ComboBox pose = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 106, Name = "wardrobePose" };
    private readonly RadioButton selection = StudioStyle.Choice("选项", true);
    private readonly RadioButton details = StudioStyle.Choice("细节", false);
    private readonly TextBox search = new() { Name = "wardrobeSearch", PlaceholderText = "搜索发型或服装",
        AccessibleName = "搜索发型或服装" };
    private readonly Label emptyCatalog = StudioStyle.Label("没有匹配的服饰。", StudioStyle.Muted);
    private readonly WardrobeCatalogGallery catalog = new();
    private readonly Panel scroll = new() { Name = "wardrobeScroll", Dock = DockStyle.Fill, AutoScroll = true, Padding = new(12, 2, 12, 6) };
    private readonly Button prepare = StudioStyle.Button("准备"), wear = StudioStyle.Button("穿戴", primary: true);
    private readonly Button unprepare = StudioStyle.Button("取消准备"), properties = StudioStyle.Button("配饰属性");
    private readonly Button remove = StudioStyle.Button("移除"), import = StudioStyle.Button("导入本地 GLB…");
    private readonly Button color = StudioStyle.Button("选择颜色");
    private readonly Label colorCaption = StudioStyle.Label("颜色", StudioStyle.Text);
    private readonly Button trimColor = StudioStyle.Button("跟随主色"), resetTrimColor = StudioStyle.Button("还原");
    private readonly Button hairDye = StudioStyle.Button("选择颜色"), resetHairBase = StudioStyle.Button("重置发材覆盖");
    private readonly NumericUpDown hairMelanin = Fraction("wardrobeHairMelanin", "自然发色黑色素");
    private readonly NumericUpDown hairRedness = Fraction("wardrobeHairRedness", "自然发色红色素");
    private readonly NumericUpDown hairRoughness = Fraction("wardrobeHairRoughness", "粗糙度");
    private readonly NumericUpDown hairWhiteness = Fraction("wardrobeHairWhiteness", "灰白发比例");
    private readonly NumericUpDown hairLightness = Fraction("wardrobeHairLightness", "灰白发明度");
    private readonly List<(Button Control, Predicate<HairBaseAppearance> CanReset)> hairResets = [];
    private readonly Label hairBaseStatus = StudioStyle.Label("保留当前发材，调整后覆盖。", StudioStyle.Muted);
    private readonly CheckBox ombreEnabled = new StudioCheckBox() { Text = "启用渐变染发", Name = "wardrobeOmbreEnabled",
        AutoSize = true, ForeColor = StudioStyle.Text };
    private readonly Button ombreColor = StudioStyle.Button("选择颜色");
    private readonly NumericUpDown ombrePlacement = Fraction("wardrobeOmbrePlacement", "过渡位置");
    private readonly NumericUpDown ombreContrast = Fraction("wardrobeOmbreContrast", "对比度");
    private readonly NumericUpDown ombreIntensity = Fraction("wardrobeOmbreIntensity", "强度");
    private readonly CheckBox highlightsEnabled = new StudioCheckBox() { Text = "启用发丝高光", Name = "wardrobeHighlightsEnabled",
        AutoSize = true, ForeColor = StudioStyle.Text };
    private readonly ComboBox highlightsVariation = new() { Name = "wardrobeHighlightsVariation",
        AccessibleName = "发丝高光样式", DropDownStyle = ComboBoxStyle.DropDownList, Width = 153 };
    private readonly Button highlightsColor = StudioStyle.Button("高光染色");
    private readonly NumericUpDown highlightsMelanin = Fraction("wardrobeHighlightsMelanin", "高光黑色素");
    private readonly NumericUpDown highlightsRedness = Fraction("wardrobeHighlightsRedness", "高光红色素");
    private readonly NumericUpDown highlightsBlending = Fraction("wardrobeHighlightsBlending", "高光混合");
    private readonly NumericUpDown highlightsIntensity = Fraction("wardrobeHighlightsIntensity", "高光强度");
    private readonly Label ombreLocal = StudioStyle.Label("渐变与高光使用内置发型的发束坐标。", StudioStyle.Muted);
    private readonly Button groomLink = StudioStyle.Button("设置 UE Groom…");
    private readonly Button authoredGroomLink = StudioStyle.Button("关联原生毛发…");
    private readonly Label groomStatus = StudioStyle.Label("穿戴发型后可设置 UE Groom", StudioStyle.Muted);
    private readonly Button outfitLink = StudioStyle.Button("设置 UE 服装…");
    private readonly Label outfitLinkStatus = StudioStyle.Label("UE 使用本地穿戴网格", StudioStyle.Muted);
    private readonly Button outfitPreview = StudioStyle.Button("载入套装预览");
    private readonly Label outfitPreviewStatus = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label outfitAutomaticSize = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label outfitFittedSize = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ToolTip outfitPreviewToolTip = new();
    private (WardrobeOutfitPreviewState State, bool CanRequest, string? Message) outfitPreviewState;
    private (string? Automatic, string? Fitted) outfitPreviewSizes;
    private bool clothingPreviewVisible = true;
    private readonly NumericUpDown fit = new() { Minimum = -1, Maximum = 1, DecimalPlaces = 2, Increment = .1m,
        Width = 70, Name = "wardrobeFit" };
    private readonly Label fitCaption = StudioStyle.Label("贴合量", StudioStyle.Text);
    private readonly Button undo = StudioStyle.Button("撤销"), redo = StudioStyle.Button("重做");
    private readonly Button apply = StudioStyle.Button("应用穿戴", primary: true), cancel = StudioStyle.Button("取消");
    private readonly Label notice = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label worn = StudioStyle.Label("当前未穿戴", StudioStyle.Accent);
    private readonly Label localWorn = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Control selectionPanel, selectionActions, detailsPanel, itemDetails, clothTrimRow, hairBasePanel,
        ombrePanel, highlightsPanel, groomPanel, outfitLinkPanel;
    private readonly Label detailTitle = StudioStyle.Heading("", 10);
    private readonly Label emptyDetails = StudioStyle.Label("先在「选项」中穿戴一件服饰。", StudioStyle.Muted);
    private readonly Dictionary<WardrobeSlot, Button> detailSlots = [];
    private readonly Dictionary<WardrobeSlot, WardrobeChoice> local = [];
    private readonly Dictionary<WardrobeSlot, WardrobeChoice> prepared = [];
    private readonly TableLayoutPanel outfitColors = Stack();
    private readonly Dictionary<string, (Button Color, Button Reset)> outfitColorControls = [];
    private UnrealOutfitPalette? displayedOutfitPalette;
    private WardrobeAppearance state = WardrobeAppearance.Empty;
    private WardrobeCatalogEntry? selected;
    private WardrobeSlot slot;
    private bool refreshing, hasBody, wardrobeRendered;
    private bool revealOutfits;

    internal event Action<WardrobeSlot>? SlotChanged;
    internal event Action? PoseChanged, ImportRequested, ApplyRequested, CancelRequested;
    internal event Action<string>? ImportPathRequested;
    internal event Action? GroomLinkRequested, AuthoredGroomLinkRequested, OutfitLinkRequested, OutfitPreviewRequested;
    internal event Action<string, Vector4?>? OutfitColorRequested;
    internal event Action<WardrobeOutfitPreset?>? OutfitRequested;
    internal event Action<bool>? NativeOutfitWearRequested;
    internal event Action<(WardrobeSlot Slot, WardrobeChoice Choice)[]>? PrepareRequested, UnprepareRequested;
    internal event Action<WardrobeSlot, WardrobeChoice?>? WearRequested;
    internal event Action<bool>? HistoryRequested;

    internal WardrobeSlot Slot => slot;

    internal void SelectSlot(WardrobeSlot value)
    {
        if (!hasBody && value.UsesBody())
            return;
        catalog.Open(value);
        if (selection.Checked)
            selected = Entries().FirstOrDefault(entry => entry.Slot == value && !entry.IsOutfit && IsWorn(entry));
        SetSlot(value);
    }

    internal BodyPose Pose => (pose.SelectedItem as string) switch
    {
        "抬臂" => new(55, 35, 0, 0, 0, 0, 0), "屈肘" => new(0, 0, 75, 65, 0, 0, 0),
        "屈膝" => new(0, 0, 0, 0, 65, 40, 0), "转头" => new(0, 0, 0, 0, 0, 0, 38), _ => default
    };

    internal float[] PreviewControls(DnaDocument head)
    {
        string[] channels = (pose.SelectedItem as string) switch
        {
            "抬眉" => ["CTRL_L_brow_raiseIn.ty", "CTRL_R_brow_raiseIn.ty", "CTRL_L_brow_raiseOut.ty", "CTRL_R_brow_raiseOut.ty"],
            "张嘴" => ["CTRL_C_jaw.ty"],
            _ => []
        };
        var controls = head.NeutralControls();
        for (int i = 0; i < controls.Length; i++)
            if (channels.Contains(head.Metadata.Controls[i].Name))
                controls[i] = head.Metadata.Controls[i].Maximum * .8f;
        return controls;
    }

    internal bool FocusSearch() => StudioSearchField.FocusQuery(search);

    internal WardrobeEditPanel()
    {
        Name = "wardrobeEditPanel";
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        StudioStyle.Input(pose);
        StudioStyle.Input(fit);
        StudioStyle.Input(highlightsVariation);
        foreach (var field in new[] { hairMelanin, hairRedness, hairRoughness, hairWhiteness, hairLightness,
            ombrePlacement, ombreContrast, ombreIntensity, highlightsMelanin, highlightsRedness, highlightsBlending,
            highlightsIntensity })
            StudioStyle.Input(field);
        notice.MaximumSize = new Size(320, 0);
        prepare.Name = "wardrobePrepare";
        unprepare.Name = "wardrobeUnprepare";
        wear.Name = "wardrobeWear";
        remove.Name = "wardrobeRemove";
        properties.Name = "wardrobeProperties";
        import.Name = "wardrobeImport";
        emptyCatalog.Name = "wardrobeSearchEmpty";
        var searchBar = new StudioSearchField(search);
        var attachments = StudioStyle.Label("附件", StudioStyle.Muted);
        attachments.Name = "wardrobeAttachmentTitle";
        attachments.BackColor = StudioStyle.Raised;
        attachments.Padding = new Padding(6, 3, 0, 3);
        selectionPanel = Stack(searchBar, emptyCatalog, catalog);
        selectionActions = Stack(attachments, EqualRow(prepare, unprepare), EqualRow(wear, remove), EqualRow(properties, import));
        selectionActions.Name = "wardrobeSelectionActions";
        trimColor.Name = "wardrobeTrimColor";
        trimColor.AccessibleName = "包边次色";
        resetTrimColor.Name = "wardrobeTrimReset";
        resetTrimColor.AccessibleName = "还原包边次色";
        clothTrimRow = Field("包边次色", trimColor, resetTrimColor);
        hairDye.Name = "wardrobeHairDye";
        hairDye.AccessibleName = "染色";
        resetHairBase.Name = "wardrobeHairBaseReset";
        hairBasePanel = Foldout("wardrobeHairBase", "发材覆盖", expanded: true,
            Foldout("wardrobeHairPigment", "自然发色参数", expanded: false,
                HairResetField("黑色素", hairMelanin,
                    value => value.Melanin is { } amount && amount != HairBaseAppearance.DefaultMelanin,
                    value => value with { Melanin = HairBaseAppearance.DefaultMelanin }),
                HairResetField("红色素", hairRedness,
                    value => value.Redness is { } amount && amount != HairBaseAppearance.DefaultRedness,
                    value => value with { Redness = HairBaseAppearance.DefaultRedness }),
                HairResetField("自然色素覆盖", null, value => value.Melanin.HasValue,
                    value => value with { Melanin = null, Redness = null })),
            HairResetField("粗糙度", hairRoughness, value => value.Roughness.HasValue, value => value with { Roughness = null }),
            HairResetField("灰白发比例", hairWhiteness, value => value.Whiteness.HasValue, value => value with { Whiteness = null }),
            HairResetField("灰白发明度", hairLightness, value => value.Lightness.HasValue, value => value with { Lightness = null }),
            HairResetField("染色", hairDye, value => value.DyeColor.HasValue, value => value with { DyeColor = null }),
            hairBaseStatus, Row(resetHairBase));
        ombreColor.Name = "wardrobeOmbreColor";
        highlightsColor.Name = "wardrobeHighlightsColor";
        highlightsVariation.Items.AddRange(["粗束 · Bold", "柔和 · Blended", "经典 · Traditional", "细束 · Thin"]);
        highlightsPanel = Foldout("wardrobeHighlights", "发丝高光", expanded: false, highlightsEnabled,
            Field("样式", highlightsVariation), Row(highlightsColor), Field("黑色素", highlightsMelanin),
            Field("红色素", highlightsRedness), Field("混合", highlightsBlending), Field("强度", highlightsIntensity));
        ombreColor.AccessibleName = "渐变发梢颜色";
        ombrePanel = Foldout("wardrobeOmbre", "渐变染发", expanded: true, ombreEnabled, Field("发梢颜色", ombreColor),
            Field("过渡位置", ombrePlacement), Field("对比度", ombreContrast), Field("强度", ombreIntensity));
        groomLink.Name = "wardrobeGroomLink";
        authoredGroomLink.Name = "wardrobeAuthoredGroomLink";
        groomStatus.AutoEllipsis = true;
        groomStatus.AutoSize = false;
        groomStatus.Height = groomStatus.PreferredHeight;
        groomPanel = Foldout("wardrobeGroom", "UE 原生毛发", expanded: false, groomStatus, Row(authoredGroomLink), Row(groomLink));
        outfitLink.Name = "wardrobeOutfitLink";
        outfitLinkStatus.Name = "wardrobeOutfitLinkStatus";
        outfitLinkStatus.AutoEllipsis = true;
        outfitLinkStatus.AutoSize = false;
        outfitLinkStatus.Height = outfitLinkStatus.PreferredHeight;
        outfitPreview.Name = "wardrobeOutfitPreview";
        outfitPreviewStatus.Name = "wardrobeOutfitPreviewStatus";
        outfitPreviewStatus.AutoEllipsis = true;
        outfitPreviewStatus.AutoSize = false;
        outfitPreviewStatus.Height = outfitLinkStatus.Height;
        foreach (var (label, name) in new[]
        {
            (outfitAutomaticSize, "wardrobeOutfitAutomaticSize"), (outfitFittedSize, "wardrobeOutfitFittedSize")
        })
        {
            label.Name = name;
            label.AutoEllipsis = true;
            label.AutoSize = false;
            label.Height = outfitLinkStatus.Height;
            label.Visible = false;
        }
        outfitColors.Name = "wardrobeOutfitColors";
        outfitLinkPanel = Foldout("wardrobeNativeOutfit", "UE 套装交接", expanded: true,
            outfitLinkStatus, Row(outfitLink, outfitPreview), outfitPreviewStatus, outfitAutomaticSize, outfitFittedSize, outfitColors);
        foreach (var key in Enum.GetValues<WardrobeSlot>())
        {
            var tab = StudioStyle.Button(SlotName(key));
            tab.Name = "wardrobeDetail" + key;
            tab.Click += (_, _) => SetSlot(key);
            detailSlots.Add(key, tab);
        }
        detailTitle.Name = "wardrobeDetailTitle";
        itemDetails = DetailGroup(detailTitle, Field(fitCaption, fit), Field(colorCaption, color),
            clothTrimRow, hairBasePanel, ombrePanel, highlightsPanel, ombreLocal, groomPanel);
        detailsPanel = Stack(Row(detailSlots.Values.Cast<Control>().ToArray()), emptyDetails, itemDetails, outfitLinkPanel);
        selection.Name = "wardrobeSelectionPage";
        details.Name = "wardrobeDetailsPage";
        worn.Name = "wardrobeWorn";
        worn.AutoEllipsis = true;
        worn.AutoSize = false;
        worn.Height = worn.PreferredHeight;
        localWorn.Name = "wardrobeLocalWorn";
        localWorn.AutoEllipsis = true;
        localWorn.AutoSize = false;
        localWorn.Height = worn.Height;
        localWorn.Visible = false;
        apply.Name = "wardrobeApply";
        cancel.Name = "wardrobeCancel";
        var header = Stack(EqualRow(selection, details), worn, localWorn);
        header.Padding = new(8, 4, 8, 0);
        scroll.Controls.Add(Stack(selectionPanel, detailsPanel));
        scroll.Resize += (_, _) =>
        {
            int width = Math.Max(1, scroll.ClientSize.Width - scroll.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            notice.MaximumSize = ombreLocal.MaximumSize = new Size(width, 0);
        };
        var footer = Stack(selectionActions, Row(StudioStyle.Label("检查姿态", StudioStyle.Muted), pose, undo, redo),
            notice, StudioStyle.CommitRow(apply, cancel));
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new(8, 4, 8, 3);
        Controls.Add(scroll);
        Controls.Add(footer);
        Controls.Add(header);
        selection.CheckedChanged += (_, _) => SwitchPage();
        details.CheckedChanged += (_, _) => SwitchPage();
        catalog.CategorySelected += key =>
        {
            if (selected?.Slot != key)
                selected = null;
            SetSlot(key);
        };
        pose.SelectedIndexChanged += (_, _) => { if (!refreshing) PoseChanged?.Invoke(); };
        search.TextChanged += (_, _) => { if (!refreshing) LoadCatalog(); };
        catalog.Selected += Choose;
        catalog.Activated += entry =>
        {
            Choose(entry);
            SetWorn(entry, !IsWorn(entry));
        };
        wear.Click += (_, _) => { if (Selected is { } entry && !IsWorn(entry)) SetWorn(entry, true); };
        remove.Click += (_, _) => { if (Selected is { } entry && IsWorn(entry)) SetWorn(entry, false); };
        prepare.Click += (_, _) =>
        {
            if (Selected is not { } entry || IsPrepared(entry))
                return;
            if (entry.IsNativeOutfit)
                OutfitPreviewRequested?.Invoke();
            else
                PrepareRequested?.Invoke(entry.Pieces());
        };
        unprepare.Click += (_, _) =>
        {
            if (Selected is { IsNativeOutfit: false } entry && IsPrepared(entry))
                UnprepareRequested?.Invoke(entry.Pieces());
        };
        properties.Click += (_, _) =>
        {
            if (Selected is { } entry && (entry.IsNativeOutfit || IsWorn(entry)))
            {
                SetSlot(entry.Slot);
                details.Checked = true;
            }
        };
        import.Click += (_, _) => ImportRequested?.Invoke();
        import.AllowDrop = true;
        import.DragEnter += (_, e) =>
        {
            if (DroppedGlb(e) is not null)
                e.Effect = DragDropEffects.Copy;
        };
        import.DragDrop += (_, e) =>
        {
            if (DroppedGlb(e) is { } file)
                ImportPathRequested?.Invoke(file);
        };
        fit.ValueChanged += (_, _) =>
        {
            if (!refreshing && state[Slot] is { } item)
                WearRequested?.Invoke(Slot, item with { Fit = (float)fit.Value });
        };
        color.Click += (_, _) => SelectColor();
        color.EnabledChanged += (_, _) => ShowColor();
        trimColor.Click += (_, _) =>
        {
            if (CanEditTrim && state[Slot] is { } item)
                PickColor(item.TrimColor ?? item.Color, selected => ChangeTrimColor(selected));
        };
        resetTrimColor.Click += (_, _) => ChangeTrimColor(null);
        hairMelanin.ValueChanged += (_, _) => ChangeHairBase(settings => settings with
        {
            Melanin = (float)hairMelanin.Value, Redness = (float)hairRedness.Value
        });
        hairRedness.ValueChanged += (_, _) => ChangeHairBase(settings => settings with
        {
            Melanin = (float)hairMelanin.Value, Redness = (float)hairRedness.Value
        });
        hairRoughness.ValueChanged += (_, _) => ChangeHairBase(settings => settings with { Roughness = (float)hairRoughness.Value });
        hairWhiteness.ValueChanged += (_, _) => ChangeHairBase(settings => settings with { Whiteness = (float)hairWhiteness.Value });
        hairLightness.ValueChanged += (_, _) => ChangeHairBase(settings => settings with { Lightness = (float)hairLightness.Value });
        hairDye.Click += (_, _) => PickColor(state[Slot]?.HairBase?.DyeColor ?? Vector3.One,
            selected => ChangeHairBase(settings => settings with { DyeColor = selected }));
        resetHairBase.Click += (_, _) => ChangeHairBase(_ => HairBaseAppearance.Empty);
        ombreEnabled.CheckedChanged += (_, _) => ChangeOmbre(settings => settings with { Enabled = ombreEnabled.Checked });
        ombrePlacement.ValueChanged += (_, _) => ChangeOmbre(settings => settings with { Shift = (float)ombrePlacement.Value });
        ombreContrast.ValueChanged += (_, _) => ChangeOmbre(settings => settings with { Contrast = (float)ombreContrast.Value });
        ombreIntensity.ValueChanged += (_, _) => ChangeOmbre(settings => settings with { Intensity = (float)ombreIntensity.Value });
        ombreColor.EnabledChanged += (_, _) =>
        {
            if (ombreColor.Enabled)
                ShowSwatch(ombreColor, CurrentOmbre.Color);
        };
        ombreColor.Click += (_, _) => PickColor(CurrentOmbre.Color,
            selected => ChangeOmbre(settings => settings with { Color = selected }));
        highlightsEnabled.CheckedChanged += (_, _) => ChangeHighlights(settings => settings with { Enabled = highlightsEnabled.Checked });
        highlightsVariation.SelectedIndexChanged += (_, _) =>
        {
            if (highlightsVariation.SelectedIndex >= 0)
                ChangeHighlights(settings => settings with { Variation = (HairHighlightVariation)highlightsVariation.SelectedIndex });
        };
        highlightsMelanin.ValueChanged += (_, _) => ChangeHighlights(settings => settings with { Melanin = (float)highlightsMelanin.Value });
        highlightsRedness.ValueChanged += (_, _) => ChangeHighlights(settings => settings with { Redness = (float)highlightsRedness.Value });
        highlightsBlending.ValueChanged += (_, _) => ChangeHighlights(settings => settings with { Blending = (float)highlightsBlending.Value });
        highlightsIntensity.ValueChanged += (_, _) => ChangeHighlights(settings => settings with { Intensity = (float)highlightsIntensity.Value });
        highlightsColor.EnabledChanged += (_, _) =>
        {
            if (highlightsColor.Enabled)
                ShowSwatch(highlightsColor, CurrentHighlights.Color);
        };
        highlightsColor.Click += (_, _) => PickColor(CurrentHighlights.Color,
            selected => ChangeHighlights(settings => settings with { Color = selected }));
        groomLink.Click += (_, _) => GroomLinkRequested?.Invoke();
        authoredGroomLink.Click += (_, _) => AuthoredGroomLinkRequested?.Invoke();
        outfitLink.Click += (_, _) => OutfitLinkRequested?.Invoke();
        outfitPreview.Click += (_, _) => OutfitPreviewRequested?.Invoke();
        Disposed += (_, _) => outfitPreviewToolTip.Dispose();
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        cancel.Click += (_, _) => CancelRequested?.Invoke();
    }

    internal void Begin(WardrobeAppearance initial, WardrobeSlot first, bool hasBody)
    {
        SetNativeOutfitThumbnail(null, null);
        this.hasBody = hasBody;
        state = initial;
        outfitPreviewState = default;
        outfitPreviewSizes = default;
        wardrobeRendered = false;
        revealOutfits = false;
        local.Clear();
        prepared.Clear();
        foreach (var key in Enum.GetValues<WardrobeSlot>())
            if (state[key] is { Local: not null } item)
                local[key] = item;
        refreshing = true;
        search.Clear();
        slot = hasBody || !first.UsesBody() ? first : WardrobeSlot.Hair;
        catalog.Reset(slot);
        selected = Entries().FirstOrDefault(entry => entry.Slot == slot && !entry.IsOutfit && IsWorn(entry));
        pose.Items.Clear();
        pose.Items.AddRange(hasBody ? ["中性", "抬臂", "屈肘", "屈膝", "转头", "抬眉", "张嘴"] : ["中性", "抬眉", "张嘴"]);
        pose.SelectedIndex = 0;
        selection.Checked = true;
        refreshing = false;
        SwitchPage();
        LoadCatalog();
        SetStatus(hasBody ? "选择一件服饰，准备并穿戴。" : "已打开头部 · 可穿戴发型。");
    }

    internal void Display(WardrobeAppearance current, bool canUndo, bool canRedo, bool dirty, bool ready)
    {
        var previousOutfit = state.UnrealOutfit;
        state = current;
        wardrobeRendered = ready;
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
        apply.Enabled = dirty && ready;
        var outfit = current.UnrealOutfit;
        if (previousOutfit?.Asset != outfit?.Asset || previousOutfit?.Palette?.WardrobeItem != outfit?.Palette?.WardrobeItem ||
            previousOutfit?.AuthoredCloth != outfit?.AuthoredCloth)
        {
            bool followNativeOutfit = previousOutfit is not null &&
                (selected?.IsNativeOutfit == true || search.TextLength != 0) &&
                catalog.Shows(WardrobeCatalogEntry.Native(previousOutfit));
            if (selected?.IsNativeOutfit == true)
                selected = outfit is null ? null : WardrobeCatalogEntry.Native(outfit);
            LoadCatalog(preservePosition: true, followNativeOutfit);
        }
        else
            UpdateControls();
    }

    internal void SetOutfitPreviewState(WardrobeOutfitPreviewState state, bool canRequest = true, string? message = null)
    {
        var next = (state, canRequest, message);
        if (outfitPreviewState == next)
            return;
        bool phaseChanged = outfitPreviewState.State != state;
        outfitPreviewState = next;
        UpdateOutfitPreview();
        if (Selected is { IsNativeOutfit: true } entry)
            UpdateAttachmentActions(entry);
        if (phaseChanged)
        {
            UpdateWornSummary();
            if (this.state.UnrealOutfit is not null)
                catalog.UpdateCards(Selected, IsWorn, IsPrepared);
        }
    }

    internal void SetNativeOutfitThumbnail(string? digest, NativeOutfitViewportRequest? request) =>
        catalog.SetNativeThumbnail(digest, request);

    internal void SetClothingPreviewVisible(bool visible)
    {
        if (clothingPreviewVisible == visible)
            return;
        clothingPreviewVisible = visible;
        UpdateWornSummary();
    }

    internal void SetOutfitPreviewSizes(string? automaticSize, string? fittedSize)
    {
        var next = (automaticSize, fittedSize);
        if (outfitPreviewSizes == next)
            return;
        outfitPreviewSizes = next;
        UpdateOutfitSizes();
    }

    internal void AddLocal(WardrobeSlot key, WardrobeLocalAsset asset)
    {
        local[key] = new("local", Vector3.One, 0, asset);
        if (prepared.TryGetValue(key, out var prior) && prior.Local is not null)
            prepared.Remove(key);
        if (key == Slot)
        {
            refreshing = true;
            search.Clear();
            refreshing = false;
            selected = Entries().Single(entry => ReferenceEquals(entry.Item, local[key]));
            catalog.Open(key);
            LoadCatalog();
        }
    }

    internal void SetPrepared((WardrobeSlot Slot, WardrobeChoice Choice)[] pieces, bool ready)
    {
        foreach (var (slot, choice) in pieces)
            if (ready)
                prepared[slot] = choice;
            else if (prepared.TryGetValue(slot, out var prior) && SameItem(prior, choice))
                prepared.Remove(slot);
        UpdateControls();
    }

    internal void SetStatus(string message, bool error = false)
    {
        notice.Text = message;
        notice.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
    }

    private WardrobeCatalogEntry? Selected => selected is { } entry && catalog.Shows(entry) ? entry : null;

    private IEnumerable<WardrobeCatalogEntry> Entries()
    {
        foreach (var key in Enum.GetValues<WardrobeSlot>())
        {
            if (!hasBody && key.UsesBody())
                continue;
            // A user document can already wear a named procedural style.
            if (state[key] is { Local: null } worn &&
                WardrobeCatalog.For(key).FirstOrDefault(preset => preset.Id == worn.Style) is { } style)
                yield return WardrobeCatalogEntry.Builtin(key, style) with { Item = worn };
            if (local.TryGetValue(key, out var imported))
                yield return LocalEntry(key, imported, "local");
            if (state[key] is { Local: not null } current && !SameItem(imported, current))
                yield return LocalEntry(key, current, "worn-local");
        }
        if (hasBody && state.UnrealOutfit is { } native)
            yield return WardrobeCatalogEntry.Native(native);

        static WardrobeCatalogEntry LocalEntry(WardrobeSlot key, WardrobeChoice item, string suffix) =>
            new($"{key.ToString().ToLowerInvariant()}-{suffix}", key, item.Local!.Name, "本地 GLB · 自动贴合绑定", item);
    }

    private void LoadCatalog(bool preservePosition = false, bool followNativeOutfit = false)
    {
        var position = scroll.AutoScrollPosition;
        var entries = Entries().ToArray();
        catalog.Display(entries, search.Text);
        bool hasMatches = entries.Any(catalog.Shows);
        bool returnToOutfits = followNativeOutfit && (state.UnrealOutfit is null || !hasMatches);
        if (followNativeOutfit && !hasMatches)
        {
            bool wasRefreshing = refreshing;
            refreshing = true;
            search.Clear();
            refreshing = wasRefreshing;
            catalog.Display(entries, search.Text);
            hasMatches = entries.Length != 0;
        }
        emptyCatalog.Text = entries.Length == 0 ? "衣橱为空。可导入自己的 GLB，或关联 UE 服装。" : "没有匹配的服饰。";
        emptyCatalog.Visible = !hasMatches;
        UpdateControls();
        if (returnToOutfits)
        {
            revealOutfits = true;
            RevealOutfitCards();
        }
        else if (preservePosition)
        {
            scroll.PerformLayout();
            scroll.AutoScrollPosition = new(-position.X, -position.Y);
        }
    }

    private void Choose(WardrobeCatalogEntry entry)
    {
        selected = entry;
        SetSlot(entry.Slot);
    }

    private void SetSlot(WardrobeSlot value)
    {
        var previous = slot;
        slot = value;
        UpdateControls();
        if (previous != value && !refreshing)
            SlotChanged?.Invoke(previous);
    }

    private void SwitchPage()
    {
        selectionPanel.Visible = selection.Checked;
        selectionActions.Visible = selection.Checked;
        detailsPanel.Visible = details.Checked;
        if (selection.Checked && Selected is { } entry)
            SetSlot(entry.Slot);
        else
            UpdateControls();
        RevealOutfitCards();
    }

    private void RevealOutfitCards()
    {
        if (!revealOutfits || !selectionPanel.Visible)
            return;
        revealOutfits = false;
        if (catalog.OpenOutfits() is { } card)
        {
            scroll.PerformLayout();
            scroll.ScrollControlIntoView(card);
        }
    }

    private static bool SameItem(WardrobeChoice? first, WardrobeChoice second) =>
        first is not null && first.Style == second.Style && ReferenceEquals(first.Local, second.Local);

    private bool IsWorn(WardrobeCatalogEntry entry) => entry.IsNativeOutfit ? state.WornUnrealOutfit is not null :
        entry.Item is { } item ? SameItem(state[entry.Slot], item) :
        state.Top?.Style == entry.Outfit!.TopStyle && state.Bottom?.Style == entry.Outfit.BottomStyle;

    private bool IsPrepared(WardrobeCatalogEntry entry) => entry.IsNativeOutfit ? outfitPreviewState.State == WardrobeOutfitPreviewState.Ready :
        entry.Item is { } item ?
        prepared.TryGetValue(entry.Slot, out var saved) && SameItem(saved, item) :
        prepared.GetValueOrDefault(WardrobeSlot.Top)?.Style == entry.Outfit!.TopStyle &&
        prepared.GetValueOrDefault(WardrobeSlot.Bottom)?.Style == entry.Outfit.BottomStyle;

    private void SetWorn(WardrobeCatalogEntry entry, bool value)
    {
        if (entry.IsNativeOutfit)
            NativeOutfitWearRequested?.Invoke(value);
        else if (entry.Outfit is { } outfit)
            OutfitRequested?.Invoke(value ? outfit : null);
        else
            WearRequested?.Invoke(entry.Slot, value ? entry.Item : null);
    }

    private void UpdateControls()
    {
        var item = state[Slot];
        var entry = Selected;
        UpdateWornSummary();
        UpdateAttachmentActions(entry);
        color.Enabled = fit.Enabled = item is not null;
        import.Text = $"导入{SlotName(Slot)} GLB…";
        itemDetails.Visible = item is not null;
        emptyDetails.Visible = item is null;
        detailTitle.Text = item is null ? "" : $"{SlotName(Slot)}  /  {WardrobeCatalog.Name(Slot, item)}";
        foreach (var (key, tab) in detailSlots)
        {
            tab.Visible = hasBody || !key.UsesBody();
            tab.Text = state[key] is not null ? $"✓ {SlotName(key)}" : SlotName(key);
            tab.BackColor = key == Slot ? StudioStyle.Selected : StudioStyle.Raised;
            tab.ForeColor = key == Slot ? StudioStyle.Accent : StudioStyle.Text;
        }
        catalog.UpdateCards(entry, IsWorn, IsPrepared);
        outfitLinkPanel.Visible = Slot.UsesBody();
        fitCaption.Text = Slot.IsFacialFiber() ? "纤维长度" : "贴合量";
        fit.AccessibleName = fitCaption.Text;
        import.Visible = !Slot.IsFacialFiber();
        if (state.UnrealOutfit is { } linked)
        {
            var type = linked.AuthoredCloth ? "UE Cloth" : "UE Outfit";
            outfitLinkStatus.Text = $"{type} · {linked.Asset[(linked.Asset.LastIndexOf('.') + 1)..]}";
            outfitLinkStatus.AccessibleDescription = linked.Asset;
        }
        else
        {
            outfitLinkStatus.Text = "UE 使用本地穿戴网格";
            outfitLinkStatus.AccessibleDescription = null;
        }
        emptyDetails.Text = Slot.UsesBody() && state.UnrealOutfit?.Palette is not null ?
            "已关联 UE 套装，可在下方编辑公开颜色。" : "先在「选项」中穿戴一件服饰。";
        UpdateOutfitPreview();
        DisplayOutfitPalette(state.UnrealOutfit?.Palette);
        refreshing = true;
        try
        {
            fit.Value = (decimal)(item?.Fit ?? 0);
            DisplayHairDetails(item);
        }
        finally { refreshing = false; }
        ShowColor();
    }

    private void UpdateAttachmentActions(WardrobeCatalogEntry? entry)
    {
        bool isWorn = entry is not null && IsWorn(entry);
        bool isPrepared = entry is not null && IsPrepared(entry);
        bool native = entry?.IsNativeOutfit == true;
        prepare.Enabled = entry is not null && !isPrepared && (!native || outfitPreviewState.CanRequest &&
            outfitPreviewState.State is not (WardrobeOutfitPreviewState.Preparing or WardrobeOutfitPreviewState.Unavailable));
        unprepare.Enabled = isPrepared && !native;
        wear.Enabled = entry is not null && !isWorn;
        remove.Enabled = isWorn;
        properties.Enabled = isWorn || native;
    }

    private void UpdateWornSummary()
    {
        var item = state[Slot];
        var authored = Slot switch
        {
            WardrobeSlot.Hair => state.AuthoredGrooms?.Hair,
            WardrobeSlot.Eyebrows => state.AuthoredGrooms?.Eyebrows,
            WardrobeSlot.Beard => state.AuthoredGrooms?.Beard,
            WardrobeSlot.PeachFuzz => state.AuthoredGrooms?.PeachFuzz,
            _ => null
        };
        string slotName = SlotName(Slot);
        string itemName = item is null ? "" : WardrobeCatalog.Name(Slot, item);
        var entry = selection.Checked ? Selected : null;
        string summary, localSummary = "";
        if (hasBody && Slot.UsesBody() && state.UnrealOutfit is { } outfit)
        {
            bool shown = !state.UnrealOutfitRemoved && outfitPreviewState.State == WardrobeOutfitPreviewState.Ready && wardrobeRendered && clothingPreviewVisible;
            string phase = state.UnrealOutfitRemoved ? "未穿戴" : outfitPreviewState.State switch
            {
                WardrobeOutfitPreviewState.Ready when !clothingPreviewVisible => "已隐藏",
                WardrobeOutfitPreviewState.Ready => shown ? "已显示" : "正在更新",
                WardrobeOutfitPreviewState.Preparing => "正在准备",
                WardrobeOutfitPreviewState.NotPrepared => "未准备",
                WardrobeOutfitPreviewState.Stale => "预览已过期",
                _ => "预览不可用"
            };
            string source = outfit.AuthoredCloth ? "UE 布料" : "UE 套装";
            summary = $"{slotName} · {source}{phase}";
            string wornState = shown ? "已选穿 · 套装覆盖" : "已选穿";
            if (entry is { IsNativeOutfit: false })
            {
                string kind = entry.Outfit is null ? "本地单件" : "本地套装";
                string selectedState = IsWorn(entry) ? wornState : IsPrepared(entry) ? "已准备" : "已选中";
                localSummary = $"{kind} · {entry.Name} · {selectedState}";
            }
            else if (item is not null)
                localSummary = $"本地单件 · {itemName} · {wornState}";
        }
        else if (entry is not null)
            summary = $"{entry.Name} · {(IsWorn(entry) ? "已穿戴" : IsPrepared(entry) ? "已准备" : "已选中")}";
        else if (authored is not null)
            summary = $"{slotName} · UE Groom · {authored.Groom[(authored.Groom.LastIndexOf('.') + 1)..]}";
        else
            summary = item is null ? $"{slotName} · 未穿戴" : $"{slotName} · 已穿戴 · {itemName}";
        if (worn.Text != summary)
        {
            worn.Text = summary;
            outfitPreviewToolTip.SetToolTip(worn, summary);
        }
        SetOptionalOutfitLabel(localWorn, localSummary);
    }

    private void SetOptionalOutfitLabel(Label label, string text)
    {
        if (label.Text == text)
            return;
        bool visibilityChanged = (label.Text.Length == 0) != (text.Length == 0);
        label.Text = text;
        if (visibilityChanged)
            label.Visible = text.Length != 0;
        outfitPreviewToolTip.SetToolTip(label, text);
    }

    private void UpdateOutfitSizes()
    {
        bool linked = hasBody && state.UnrealOutfit is not null;
        bool ready = linked && outfitPreviewState.State == WardrobeOutfitPreviewState.Ready;
        var (automatic, fitted) = outfitPreviewSizes;
        SetOptionalOutfitLabel(outfitAutomaticSize, linked && !string.IsNullOrWhiteSpace(automatic) ? $"自动推荐尺码 · {automatic}" : "");
        SetOptionalOutfitLabel(outfitFittedSize, ready && !string.IsNullOrWhiteSpace(fitted) ? $"实际拟合尺码 · {fitted}" : "");
    }

    private void UpdateOutfitPreview()
    {
        bool linked = hasBody && state.UnrealOutfit is not null;
        outfitPreview.Visible = outfitPreviewStatus.Visible = linked;
        var (preview, canRequest, message) = outfitPreviewState;
        outfitPreview.Enabled = linked && canRequest && preview is not
            (WardrobeOutfitPreviewState.Unavailable or WardrobeOutfitPreviewState.Preparing);
        outfitPreview.Text = preview switch
        {
            WardrobeOutfitPreviewState.Preparing => "准备中…",
            WardrobeOutfitPreviewState.Ready or WardrobeOutfitPreviewState.Stale => "更新套装预览",
            _ => "载入套装预览"
        };
        string status = preview switch
        {
            WardrobeOutfitPreviewState.NotPrepared => "未准备",
            WardrobeOutfitPreviewState.Preparing => "正在准备",
            WardrobeOutfitPreviewState.Ready => state.UnrealOutfitRemoved ? "已准备" : "可显示",
            WardrobeOutfitPreviewState.Stale => "已过期",
            _ => "不可用"
        };
        outfitPreviewStatus.Text = string.IsNullOrWhiteSpace(message) ? $"本地套装预览 · {status}" :
            $"本地套装预览 · {status} · {message}";
        outfitPreviewStatus.ForeColor = preview == WardrobeOutfitPreviewState.Ready ? StudioStyle.Accent : StudioStyle.Muted;
        outfitPreview.AccessibleDescription = outfitPreviewStatus.Text;
        outfitPreviewToolTip.SetToolTip(outfitPreviewStatus, outfitPreviewStatus.Text);
        outfitPreviewToolTip.SetToolTip(outfitPreview, outfitPreviewStatus.Text);
        UpdateOutfitSizes();
    }

    private void ShowColor()
    {
        if (state[Slot] is { } item)
        {
            ShowSwatch(color, item.HairBase?.NaturalColor(item.Color) ?? item.Color);
            if (CanEditTrim)
            {
                trimColor.Text = item.TrimColor.HasValue ? "选择颜色" : "跟随主色";
                resetTrimColor.Enabled = item.TrimColor.HasValue;
                ShowSwatch(trimColor, item.TrimColor ?? item.Color);
            }
        }
    }

    private void DisplayOutfitPalette(UnrealOutfitPalette? palette)
    {
        outfitColors.Visible = palette is not null;
        if (ReferenceEquals(palette, displayedOutfitPalette))
            return;
        var prior = displayedOutfitPalette;
        displayedOutfitPalette = palette;
        if (prior?.WardrobeItem != palette?.WardrobeItem ||
            (prior is not null && palette is not null &&
                !prior.Colors.Select(row => (row.Id, row.Slot, row.Parameter, row.Label))
                    .SequenceEqual(palette.Colors.Select(row => (row.Id, row.Slot, row.Parameter, row.Label)))))
        {
            outfitColors.SuspendLayout();
            foreach (Control control in outfitColors.Controls.Cast<Control>().ToArray())
                control.Dispose();
            outfitColors.RowCount = 0;
            outfitColorControls.Clear();
            if (palette is not null)
            {
                Add(StudioStyle.Label("公开颜色 · 用于 UE 套装材质", StudioStyle.Muted));
                foreach (var group in palette.Colors.GroupBy(row => row.Slot, StringComparer.OrdinalIgnoreCase))
                    Add(Foldout("wardrobeOutfitSlot-" + group.Key, group.Key, expanded: true,
                        group.Select(ColorRow).ToArray()));
            }
            outfitColors.ResumeLayout();
        }
        if (palette is null)
            return;
        foreach (var row in palette.Colors)
        {
            var (colorButton, reset) = outfitColorControls[row.Id];
            ShowOutfitColor(colorButton, row);
            reset.Enabled = row.Override.HasValue;
        }

        void Add(Control control)
        {
            control.Dock = DockStyle.Top;
            control.Margin = new Padding(0, 0, 0, 5);
            outfitColors.Controls.Add(control, 0, outfitColors.RowCount++);
        }

        Control ColorRow(UnrealOutfitColor row)
        {
            var colorButton = StudioStyle.Button("UE 默认");
            colorButton.Name = "wardrobeOutfitColor-" + row.Id;
            colorButton.AccessibleName = row.Label;
            colorButton.AccessibleDescription = $"{row.Slot} · {row.Parameter}";
            colorButton.EnabledChanged += (_, _) =>
            {
                if (colorButton.Enabled && CurrentColor(row.Id) is { } current)
                    ShowOutfitColor(colorButton, current);
            };
            colorButton.Click += (_, _) =>
            {
                if (CurrentColor(row.Id) is not { } current)
                    return;
                var value = current.Override ?? current.Default;
                PickColor(new(value.X, value.Y, value.Z), chosen => ChangeOutfitColor(row.Id, new Vector4(chosen, value.W)));
            };
            var reset = StudioStyle.Button("↶");
            reset.Name = colorButton.Name + "Reset";
            reset.AccessibleName = "还原 " + row.Label;
            reset.Padding = Padding.Empty;
            reset.Margin = new Padding(2, 0, 0, 0);
            reset.Click += (_, _) => ChangeOutfitColor(row.Id, null);
            outfitColorControls.Add(row.Id, (colorButton, reset));
            return MaterialPanelControls.Property(row.Label, colorButton, reset);
        }

        UnrealOutfitColor? CurrentColor(string id) => state.UnrealOutfit?.Palette?.Colors.FirstOrDefault(value => value.Id == id);
    }

    private static void ShowOutfitColor(Button button, UnrealOutfitColor row)
    {
        var value = row.Override ?? row.Default;
        button.Text = row.Override.HasValue ? "选择颜色" : "UE 默认";
        ShowSwatch(button, new(value.X, value.Y, value.Z));
    }

    private void ChangeOutfitColor(string id, Vector4? value)
    {
        if (Slot.UsesBody() && state.UnrealOutfit?.Palette is not null)
            OutfitColorRequested?.Invoke(id, value);
    }

    private void SelectColor()
    {
        if (state[Slot] is { } item)
            PickColor(item.HairBase?.NaturalColor(item.Color) ?? item.Color, ChangeMainColor);
    }

    private void ChangeMainColor(Vector3 selected)
    {
        if (state[Slot] is not { } item)
            return;
        var settings = item.HairBase is { } original ? original with { Melanin = null, Redness = null } : null;
        WearRequested?.Invoke(Slot, item with { Color = selected, HairBase = settings is { IsEmpty: false } ? settings : null });
    }

    private HairOmbreAppearance CurrentOmbre => state.Hair?.Ombre ?? HairOmbreAppearance.Default;
    private HairHighlightsAppearance CurrentHighlights => state.Hair?.Highlights ?? HairHighlightsAppearance.Default;

    private void DisplayHairDetails(WardrobeChoice? item)
    {
        bool hair = Slot == WardrobeSlot.Hair;
        bool supportsOmbre = hair && item is { Local: null, Style: not "local" };
        bool supportsHairBase = !Slot.UsesBody() && item is { Local: null };
        bool supportsClothTrim = CanEditTrim;
        colorCaption.Text = supportsHairBase ? "自然发色" : supportsClothTrim ? "主色" : "颜色";
        color.AccessibleName = colorCaption.Text;
        clothTrimRow.Visible = supportsClothTrim;
        hairBasePanel.Visible = supportsHairBase;
        var hairBase = item?.HairBase;
        if (supportsHairBase)
        {
            hairMelanin.Value = (decimal)(hairBase?.Melanin ?? HairBaseAppearance.DefaultMelanin);
            hairRedness.Value = (decimal)(hairBase?.Redness ?? HairBaseAppearance.DefaultRedness);
            hairRoughness.Value = (decimal)(hairBase?.Roughness ?? HairBaseAppearance.DefaultRoughness);
            hairWhiteness.Value = (decimal)(hairBase?.Whiteness ?? 0);
            hairLightness.Value = (decimal)(hairBase?.Lightness ?? HairBaseAppearance.DefaultLightness);
            ShowSwatch(hairDye, hairBase?.DyeColor ?? Vector3.One);
            foreach (var (control, canReset) in hairResets)
                control.Enabled = hairBase is not null && canReset(hairBase);
            resetHairBase.Enabled = hairBase is not null;
            hairBaseStatus.Text = hairBase is null ? "保留当前发材，调整后覆盖。" : "仅覆盖已调整的发材参数。";
        }
        ombrePanel.Visible = supportsOmbre;
        highlightsPanel.Visible = supportsOmbre;
        ombreLocal.Visible = hair && item is { Local: not null };
        groomPanel.Visible = !Slot.UsesBody();
        groomLink.Visible = hair;
        groomLink.Enabled = hair && item is not null;
        string? groomPath = item?.Groom?.Groom;
        var authoredNames = state.AuthoredGrooms?.Items().Select(link => link.Slot.Label()).ToArray();
        groomStatus.Text = authoredNames is { Length: > 0 } ? string.Join("、", authoredNames) :
            item is null ? "可关联本机 UE 项目中的 Groom" : groomPath is null ? "UE 使用本地预览网格" :
            $"UE Groom · {groomPath[(groomPath.LastIndexOf('.') + 1)..]}";
        groomStatus.AccessibleDescription = groomPath;
        var settings = CurrentOmbre;
        ombreEnabled.Checked = settings.Enabled;
        ombrePlacement.Value = (decimal)settings.Shift;
        ombreContrast.Value = (decimal)settings.Contrast;
        ombreIntensity.Value = (decimal)settings.Intensity;
        ombreColor.Enabled = ombrePlacement.Enabled = ombreContrast.Enabled = ombreIntensity.Enabled = supportsOmbre && settings.Enabled;
        if (ombreColor.Enabled)
            ShowSwatch(ombreColor, settings.Color);
        var highlights = CurrentHighlights;
        highlightsEnabled.Checked = highlights.Enabled;
        highlightsVariation.SelectedIndex = (int)highlights.Variation;
        highlightsMelanin.Value = (decimal)highlights.Melanin;
        highlightsRedness.Value = (decimal)highlights.Redness;
        highlightsBlending.Value = (decimal)highlights.Blending;
        highlightsIntensity.Value = (decimal)highlights.Intensity;
        highlightsColor.Enabled = highlightsVariation.Enabled = highlightsMelanin.Enabled = highlightsRedness.Enabled =
            highlightsBlending.Enabled = highlightsIntensity.Enabled = supportsOmbre && highlights.Enabled;
        if (highlightsColor.Enabled)
            ShowSwatch(highlightsColor, highlights.Color);
    }

    private bool CanEditTrim => Slot.UsesBody() && state.WornUnrealOutfit is null && state[Slot] is { Local: null };

    private void ChangeTrimColor(Vector3? value)
    {
        if (!refreshing && CanEditTrim && state[Slot] is { } item && item.TrimColor != value)
            WearRequested?.Invoke(Slot, item with { TrimColor = value });
    }

    private void ChangeHairBase(Func<HairBaseAppearance, HairBaseAppearance> edit)
    {
        if (refreshing || Slot.UsesBody() || state[Slot] is not { Local: null } item)
            return;
        var original = item.HairBase ?? HairBaseAppearance.Empty;
        var changed = edit(original);
        if (changed != original)
            WearRequested?.Invoke(Slot, item with { HairBase = changed.IsEmpty ? null : changed });
    }

    private Control HairResetField(string label, Control? field, Predicate<HairBaseAppearance> canReset,
        Func<HairBaseAppearance, HairBaseAppearance> reset)
    {
        var button = StudioStyle.Button(field is null ? "还原" : "↶");
        button.Name = (field?.Name ?? "wardrobeHairPigment") + "Reset";
        button.AccessibleName = $"还原{label}";
        if (field is not null)
        {
            button.Padding = Padding.Empty;
            button.Margin = new Padding(2, 0, 0, 0);
        }
        button.Click += (_, _) => ChangeHairBase(reset);
        hairResets.Add((button, canReset));
        return field is null ? Field(label, button) : MaterialPanelControls.Property(label, field, button);
    }

    private void ChangeOmbre(Func<HairOmbreAppearance, HairOmbreAppearance> edit)
    {
        if (refreshing || Slot != WardrobeSlot.Hair || state.Hair is not { Local: null, Style: not "local" } item)
            return;
        var original = CurrentOmbre;
        var changed = edit(original);
        if (changed != original)
            WearRequested?.Invoke(WardrobeSlot.Hair, item with { Ombre = changed });
    }

    private void ChangeHighlights(Func<HairHighlightsAppearance, HairHighlightsAppearance> edit)
    {
        if (refreshing || Slot != WardrobeSlot.Hair || state.Hair is not { Local: null, Style: not "local" } item)
            return;
        var original = CurrentHighlights;
        var changed = edit(original);
        if (changed != original)
            WearRequested?.Invoke(WardrobeSlot.Hair, item with { Highlights = changed });
    }

    private static void ShowSwatch(Button button, Vector3 value)
    {
        button.BackColor = SurfaceEditPanel.DisplayColor(value);
        button.ForeColor = button.BackColor.GetBrightness() > .55f ? StudioStyle.Surface : StudioStyle.Text;
    }

    private void PickColor(Vector3 initial, Action<Vector3> set)
    {
        using var dialog = new ColorDialog { Color = SurfaceEditPanel.DisplayColor(initial), FullOpen = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            set(new(Linear(dialog.Color.R), Linear(dialog.Color.G), Linear(dialog.Color.B)));

        static float Linear(byte channel)
        {
            float v = channel / 255f;
            return v <= .04045f ? v / 12.92f : MathF.Pow((v + .055f) / 1.055f, 2.4f);
        }
    }

    private static NumericUpDown Fraction(string name, string label) => new()
    {
        Name = name, AccessibleName = label, Width = 70,
        Minimum = 0, Maximum = 1, DecimalPlaces = 2, Increment = .05m
    };

    private static TableLayoutPanel DetailGroup(params Control[] controls)
    {
        var group = Stack(controls);
        group.Padding = new Padding(8, 7, 8, 3);
        group.BackColor = StudioStyle.Raised;
        return group;
    }

    private static Control Foldout(string name, string label, bool expanded, params Control[] controls)
    {
        var content = DetailGroup(controls);
        var heading = new StudioDisclosure(label) { Name = name + "Group" };
        heading.Click += (_, _) => { expanded = !expanded; Display(); };
        Display();
        return Stack(heading, content);

        void Display()
        {
            heading.Expanded = expanded;
            content.Visible = expanded;
        }
    }

    private static Control Field(string text, params Control[] fields) => Field(StudioStyle.Label(text, StudioStyle.Text), fields);

    private static Control Field(Label label, params Control[] fields)
    {
        label.Anchor = AnchorStyles.Left;
        var row = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = fields.Length + 1 };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(label, 0, 0);
        for (int i = 0; i < fields.Length; i++)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.Controls.Add(fields[i], i + 1, 0);
        }
        return row;
    }

    private static string SlotName(WardrobeSlot slot) => slot.Label();

    private static string? DroppedGlb(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files &&
        Path.GetExtension(files[0]).Equals(".glb", StringComparison.OrdinalIgnoreCase) && File.Exists(files[0]) ? files[0] : null;

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    private TableLayoutPanel EqualRow(params ButtonBase[] buttons)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = buttons.Length, RowCount = 1 };
        row.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(34)));
        for (int i = 0; i < buttons.Length; i++)
        {
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / buttons.Length));
            var button = buttons[i];
            button.AutoSize = false;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(2, 0, 2, 0);
            button.Padding = Padding.Empty;
            row.Controls.Add(button, i, 0);
        }
        return row;
    }

    private static TableLayoutPanel Stack(params Control[] controls)
    {
        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        table.ColumnStyles.Add(new(SizeType.Percent, 100));
        foreach (var control in controls)
        {
            control.Dock = DockStyle.Top;
            control.Margin = new Padding(0, 0, 0, 5);
            table.Controls.Add(control, 0, table.RowCount++);
        }
        return table;
    }
}
