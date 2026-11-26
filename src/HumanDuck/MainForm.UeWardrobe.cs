namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record OutfitSizeChoice(string? Value, string Label);

    internal void SetWardrobeNativeOutfit(UnrealOutfitAsset? outfit)
    {
        if (wardrobeEditor is not { Character: not null } editor || busy || closing || viewportFailed ||
            outfit is { IsValid: false })
            return;
        bool removed = editor.State.UnrealOutfitRemoved && outfit is not null &&
            string.Equals(editor.State.UnrealOutfit?.Asset, outfit.Asset, StringComparison.OrdinalIgnoreCase);
        var next = editor.State with { UnrealOutfit = outfit, UnrealOutfitRemoved = removed };
        if (next.WornUnrealOutfit is { AuthoredCloth: false, Asset: UnrealOutfitAsset.LocalDefaultGarment } &&
            next.Top is null && next.Bottom is null)
            next = WearOutfitPreview(next, WardrobeOutfits.Presets[0]);
        ChangeWardrobe(editor, next);
    }

    private void ChooseWardrobeNativeOutfit()
    {
        if (wardrobeEditor is not { Character: not null } editor || busy || closing || viewportFailed)
            return;
        var selected = editor.State.UnrealOutfit;
        using var dialog = new Form { Name = "wardrobeOutfitDialog", Text = "设置 UE 服装", ClientSize = new Size(650, 738),
            AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false };
        StudioStyle.Dialog(dialog);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 1, Padding = new Padding(16) };
        content.Controls.Add(StudioStyle.Heading("离线套装交接"));
        var hint = StudioStyle.Label("", StudioStyle.Muted);
        hint.Margin = new Padding(0, 4, 0, 8);
        content.Controls.Add(hint);
        var type = new ComboBox { Name = "wardrobeNativeOutfitType", AccessibleName = "UE 服装类型",
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        type.Items.AddRange(["Chaos Outfit · 适配体型", "Chaos Cloth · 实时模拟"]);
        type.SelectedIndex = selected?.AuthoredCloth == true ? 1 : 0;
        var asset = new TextBox { Name = "wardrobeNativeOutfitAsset", Text = selected?.Asset ?? "",
            AccessibleName = "UE 服装资产引用", Dock = DockStyle.Top, MaxLength = 640 };
        var wardrobeItem = new TextBox { Name = "wardrobeNativeOutfitItem", Text = selected?.Palette?.WardrobeItem ?? "",
            AccessibleName = "UE 衣橱资产引用", Dock = DockStyle.Top, MaxLength = 640 };
        var size = new ComboBox { Name = "wardrobeNativeOutfitSourceSize", DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "源服装尺码", Width = 285, DisplayMember = nameof(OutfitSizeChoice.Label) };
        StudioStyle.Input(size);
        var readSizes = StudioStyle.Button("读取 UE 尺码");
        readSizes.Name = "wardrobeNativeOutfitReadSizes";
        var sizeRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false };
        sizeRow.Controls.AddRange([size, readSizes]);
        AddField("UE 服装类型", type);
        AddField("UE 服装资产引用", asset);
        var wardrobeItemLabel = AddField("UE 衣橱资产引用（可选，用于读取公开颜色）", wardrobeItem);
        var sizeLabel = AddField("源服装尺码覆盖", sizeRow, styleInput: false);
        var prune = FittingControl("wardrobeNativeOutfitPrune", "剪除低权重");
        var pruneLabel = AddField("剪除低权重（需服装源尺码提供选区）", prune);
        var relax = FittingControl("wardrobeNativeOutfitRelax", "平滑蒙皮权重");
        var relaxLabel = AddField("平滑蒙皮权重（需服装源尺码提供选区）", relax);
        var hammer = FittingControl("wardrobeNativeOutfitHammer", "锤平蒙皮权重");
        var hammerLabel = AddField("锤平蒙皮权重（向选区外邻点匹配权重）", hammer);
        var clamp = FittingControl("wardrobeNativeOutfitClamp", "限制蒙皮权重数量");
        var clampLabel = AddField("限制蒙皮权重数量（需服装源尺码提供选区）", clamp);
        var normalize = FittingControl("wardrobeNativeOutfitNormalize", "归一化蒙皮权重", "使用 UE 默认（开启）");
        var normalizeLabel = AddField("归一化蒙皮权重（UE 装配时处理服装选区）", normalize);
        var customRegion = FittingControl("wardrobeNativeOutfitCustomRegion", "自定义区域缩放");
        var customRegionLabel = AddField("自定义区域缩放（使用服装源尺码的局部区域）", customRegion);
        var resizeUV = FittingControl("wardrobeNativeOutfitResizeUV", "缩放 UV");
        var resizeUVLabel = AddField("缩放 UV（需源服装允许且材质支持）", resizeUV);
        var feedback = StudioStyle.Label("", StudioStyle.Muted);
        feedback.Name = "wardrobeNativeOutfitFeedback";
        feedback.Margin = new Padding(0, 4, 0, 6);
        content.Controls.Add(feedback);
        var confirm = StudioStyle.Button("保存关联", primary: true);
        confirm.Name = "wardrobeNativeOutfitSave";
        confirm.DialogResult = DialogResult.OK;
        var cancel = StudioStyle.Button("取消");
        cancel.DialogResult = DialogResult.Cancel;
        var useLocal = StudioStyle.Button("填入本机 MetaHuman 默认套装");
        useLocal.Name = "wardrobeNativeOutfitStock";
        var unlink = StudioStyle.Button("清除关联");
        unlink.Name = "wardrobeNativeOutfitClear";
        unlink.Enabled = selected is not null;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([confirm, cancel, useLocal, unlink]);
        content.Controls.Add(actions);
        dialog.Controls.Add(content);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        bool clear = false;
        bool rebuilding = false;
        bool readUnavailable = false;
        string? shownPath = null, readPath = null, message = null;
        UnrealOutfitSizeList? loaded = null;
        CancellationTokenSource? request = null;
        unrealTarget ??= UnrealCharacterTransfer.ReadTarget();
        useLocal.Click += (_, _) =>
        {
            type.SelectedIndex = 0;
            asset.Text = UnrealOutfitAsset.LocalDefaultGarment;
            if (!string.Equals(selected?.Asset, UnrealOutfitAsset.LocalDefaultGarment, StringComparison.OrdinalIgnoreCase))
                wardrobeItem.Clear();
        };
        unlink.Click += (_, _) => { clear = true; dialog.DialogResult = DialogResult.OK; };
        asset.TextChanged += (_, _) => Refresh();
        wardrobeItem.TextChanged += (_, _) =>
        {
            message = null;
            readUnavailable = false;
            Refresh();
        };
        size.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        prune.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        relax.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        hammer.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        clamp.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        normalize.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        customRegion.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        resizeUV.SelectedIndexChanged += (_, _) => { if (!rebuilding) Refresh(); };
        type.SelectedIndexChanged += (_, _) => Refresh();
        dialog.FormClosing += (_, _) => request?.Cancel();
        readSizes.Click += async (_, _) => await ReadSizesAsync();
        Refresh();
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        if (clear)
            SetWardrobeNativeOutfit(null);
        else if (UnrealAssetReference.Normalize(asset.Text) is { } path)
        {
            bool cloth = type.SelectedIndex == 1;
            bool? pruneValue = cloth ? null : SelectedOverride(prune);
            bool? relaxValue = cloth ? null : SelectedOverride(relax);
            bool? hammerValue = cloth ? null : SelectedOverride(hammer);
            bool? clampValue = cloth ? null : SelectedOverride(clamp);
            bool? customRegionValue = cloth ? null : SelectedOverride(customRegion);
            bool? resizeUVValue = cloth ? null : SelectedOverride(resizeUV);
            bool? normalizeValue = cloth ? null : SelectedOverride(normalize);
            bool advanced = relaxValue.HasValue || hammerValue.HasValue || clampValue.HasValue || customRegionValue.HasValue ||
                resizeUVValue.HasValue || normalizeValue.HasValue;
            var next = new UnrealOutfitAsset(path, cloth ? null : SelectedSize(), AuthoredCloth: cloth,
                PruneSkinWeights: advanced ? null : pruneValue,
                Fitting: advanced ? new(pruneValue, relaxValue, hammerValue, clampValue, customRegionValue, resizeUVValue, normalizeValue) : null,
                Palette: cloth ? null : Palette(path));
            bool wasPreviewed = editor.Head.NativeOutfitPreview is not null &&
                path.Equals(selected?.Asset, StringComparison.OrdinalIgnoreCase);
            SetWardrobeNativeOutfit(next);
            if (wasPreviewed && editor.Head.NativeOutfitPreview is null && NativeOutfitPreviewFitKey.For(next) is not null &&
                unrealTarget is { IsAvailable: true })
                _ = RefitWardrobeSettingAsync(editor, next);
        }

        async Task RefitWardrobeSettingAsync(WardrobeEditor expectedEditor, UnrealOutfitAsset expectedOutfit)
        {
            if (wardrobePreviewTask is { } rendering)
                await rendering;
            if (ReferenceEquals(wardrobeEditor, expectedEditor) && expectedEditor.State.UnrealOutfit == expectedOutfit &&
                expectedEditor.Head.NativeOutfitPreview is null)
                RequestNativeOutfitPreview();
        }

        bool WantsPalette() => !string.IsNullOrWhiteSpace(wardrobeItem.Text);
        UnrealOutfitPalette? Palette(string? path)
        {
            if (path is null || UnrealAssetReference.Normalize(wardrobeItem.Text) is not { } item)
                return null;
            var previous = string.Equals(selected?.Asset, path, StringComparison.OrdinalIgnoreCase) ? selected!.Palette : null;
            if (string.Equals(readPath, path, StringComparison.OrdinalIgnoreCase) && loaded?.Palette is { } next &&
                item.Equals(next.WardrobeItem, StringComparison.OrdinalIgnoreCase))
                return next.KeepOverrides(previous);
            return item.Equals(previous?.WardrobeItem, StringComparison.OrdinalIgnoreCase) ? previous : null;
        }

        string? SelectedSize() => (size.SelectedItem as OutfitSizeChoice)?.Value;
        static bool? SelectedOverride(ComboBox control) => control.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        static int ChoiceIndex(bool? value) => value switch { true => 1, false => 2, _ => 0 };

        static ComboBox FittingControl(string name, string label, string defaultLabel = "使用 UE 默认")
        {
            var control = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList,
                AccessibleName = label, Width = 285 };
            control.Items.AddRange([defaultLabel, "开启", "关闭"]);
            control.SelectedIndex = 0;
            return control;
        }

        Label AddField(string label, Control field, bool styleInput = true)
        {
            var caption = StudioStyle.Label(label, StudioStyle.Text);
            content.Controls.Add(caption);
            if (styleInput)
                StudioStyle.Input(field);
            content.Controls.Add(field);
            return caption;
        }

        void FillSizes(string? preferred)
        {
            rebuilding = true;
            size.BeginUpdate();
            try
            {
                size.Items.Clear();
                var recommendation = OutfitSizeRecommendation(editor, shownPath);
                size.Items.Add(new OutfitSizeChoice(null, recommendation is null ? "自动 · 按当前体型" : $"自动 · {recommendation}"));
                var names = string.Equals(shownPath, readPath, StringComparison.OrdinalIgnoreCase) ? loaded?.Names : null;
                if (names is not null)
                    foreach (string name in names)
                        size.Items.Add(new OutfitSizeChoice(name, name));
                int chosen = size.Items.Cast<OutfitSizeChoice>().ToList().FindIndex(choice =>
                    string.Equals(choice.Value, preferred, StringComparison.OrdinalIgnoreCase));
                if (chosen < 0 && preferred is not null)
                    chosen = size.Items.Add(new OutfitSizeChoice(preferred, $"{preferred} · 已保存"));
                size.SelectedIndex = Math.Max(0, chosen);
            }
            finally
            {
                size.EndUpdate();
                rebuilding = false;
            }
        }

        async Task ReadSizesAsync()
        {
            if (request is not null || type.SelectedIndex != 0 || unrealTarget is not { IsAvailable: true } target ||
                UnrealAssetReference.Normalize(asset.Text) is not { } path)
                return;
            string? item = UnrealAssetReference.Normalize(wardrobeItem.Text);
            if (WantsPalette() && item is null)
                return;
            string? preferred = SelectedSize();
            using var current = new CancellationTokenSource();
            request = current;
            Refresh();
            try
            {
                var result = await UnrealOutfitSizes.ReadAsync(target, path, item, current.Token);
                if (dialog.IsDisposed || current.IsCancellationRequested)
                    return;
                loaded = result;
                readPath = path;
                readUnavailable = false;
                message = result.Skipped == 0 ? $"已读取 {result.Names.Length} 个源尺码。" :
                    $"已读取 {result.Names.Length} 个源尺码，另有 {result.Skipped} 个不可用于交接。";
                if (result.Palette is { } palette)
                    message += $"已读取 {palette.Colors.Length} 项公开颜色。";
                FillSizes(preferred);
            }
            catch (OperationCanceledException) when (current.IsCancellationRequested) { }
            catch (InvalidDataException error)
            {
                readUnavailable = true;
                message = error.Message;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or TimeoutException)
            {
                message = error.Message;
            }
            finally
            {
                request = null;
                if (!dialog.IsDisposed)
                    Refresh();
            }
        }

        void Refresh()
        {
            bool cloth = type.SelectedIndex == 1;
            string? path = UnrealAssetReference.Normalize(asset.Text);
            if (size.Items.Count == 0 || !string.Equals(shownPath, path, StringComparison.OrdinalIgnoreCase))
            {
                shownPath = path;
                message = null;
                readUnavailable = false;
                bool sameAsset = selected is { AuthoredCloth: false } && string.Equals(selected.Asset, path, StringComparison.OrdinalIgnoreCase);
                FillSizes(sameAsset ? selected!.SourceSize : null);
                rebuilding = true;
                prune.SelectedIndex = ChoiceIndex(sameAsset ? selected!.PruneOverride : null);
                relax.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.RelaxSkinWeights : null);
                hammer.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.HammerSkinWeights : null);
                clamp.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.ClampSkinWeights : null);
                normalize.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.NormalizeSkinWeights : null);
                customRegion.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.CustomRegionResizing : null);
                resizeUV.SelectedIndex = ChoiceIndex(sameAsset ? selected!.Fitting?.ResizeUVs : null);
                rebuilding = false;
            }
            bool reading = request is not null;
            bool targetReady = unrealTarget is { IsAvailable: true };
            bool wantsPalette = WantsPalette();
            bool validItem = !wantsPalette || UnrealAssetReference.Normalize(wardrobeItem.Text) is not null;
            bool paletteReady = !wantsPalette || Palette(path) is not null;
            var normalizeSizes = string.Equals(path, readPath, StringComparison.OrdinalIgnoreCase) ? loaded?.NormalizeSizes : null;
            bool normalizeUnavailable = normalizeSizes is not null && (SelectedSize() is { } sourceSize
                ? !normalizeSizes.Contains(sourceSize, StringComparer.OrdinalIgnoreCase) : normalizeSizes.Length == 0);
            bool normalizeOverride = SelectedOverride(normalize).HasValue;
            type.Enabled = asset.Enabled = wardrobeItem.Enabled = useLocal.Enabled = !reading;
            unlink.Enabled = selected is not null && !reading;
            size.Enabled = !reading && size.Items.Count > 1;
            sizeLabel.Visible = sizeRow.Visible = !cloth;
            wardrobeItemLabel.Visible = wardrobeItem.Visible = !cloth;
            pruneLabel.Visible = prune.Visible = !cloth;
            relaxLabel.Visible = relax.Visible = !cloth;
            hammerLabel.Visible = hammer.Visible = !cloth;
            clampLabel.Visible = clamp.Visible = !cloth;
            normalizeLabel.Visible = normalize.Visible = !cloth;
            customRegionLabel.Visible = customRegion.Visible = !cloth;
            resizeUVLabel.Visible = resizeUV.Visible = !cloth;
            prune.Enabled = relax.Enabled = hammer.Enabled = clamp.Enabled = customRegion.Enabled = resizeUV.Enabled = !reading;
            normalize.Enabled = !reading && (!normalizeUnavailable || normalizeOverride);
            normalizeLabel.Text = normalizeUnavailable ? "归一化蒙皮权重（该源尺码无可用选区）" :
                "归一化蒙皮权重（UE 装配时处理服装选区）";
            readSizes.Enabled = !reading && !cloth && targetReady && path is not null && validItem;
            readSizes.Text = wantsPalette ? "读取尺码与颜色" : "读取 UE 尺码";
            hint.Text = cloth
                ? "选择为当前体型制作的 Chaos Cloth 资产，须含模拟网格和碰撞。\n布料在目标 UE 项目实时模拟，Human鸭 显示本地穿戴网格。"
                : "选择目标 UE 项目中的 Chaos Outfit 资产，按当前体型适配套装。\nHuman鸭 显示本地穿戴网格。";
            bool preserving = selected is { AuthoredCloth: false } &&
                string.Equals(selected.Asset, path, StringComparison.OrdinalIgnoreCase) && SelectedSize() == selected.SourceSize &&
                SelectedOverride(prune) == selected.PruneOverride &&
                SelectedOverride(relax) == selected.Fitting?.RelaxSkinWeights &&
                SelectedOverride(hammer) == selected.Fitting?.HammerSkinWeights &&
                SelectedOverride(clamp) == selected.Fitting?.ClampSkinWeights &&
                SelectedOverride(normalize) == selected.Fitting?.NormalizeSkinWeights &&
                SelectedOverride(customRegion) == selected.Fitting?.CustomRegionResizing &&
                SelectedOverride(resizeUV) == selected.Fitting?.ResizeUVs;
            confirm.Enabled = !reading && path is not null && (cloth || paletteReady && (!normalizeUnavailable || !normalizeOverride) &&
                (!readUnavailable || preserving));
            feedback.Text = reading ? "正在从本机 UE 读取 Outfit 尺码…" : path is null ? "请填写有效的本机资产引用。" :
                cloth ? "关联会随人物库和 UE 角色包保存。" : !validItem ? "请填写有效的 UE 衣橱资产引用。" :
                normalizeUnavailable && normalizeOverride ?
                    "此尺码没有归一化选区，请恢复 UE 默认或选择受支持的源尺码。" : message ?? (targetReady ?
                    wantsPalette ? "点击读取尺码与颜色，在细节中编辑公开颜色。" : "点击读取 UE 尺码以选择资产内的源尺码。" :
                    wantsPalette ? "请先在装配页设置本机 UE，再读取衣橱资产。" :
                    "可保存自动选择。要读取源尺码，请先在装配页设置本机 UE。");
        }
    }

    internal void SetWardrobeGroom(UnrealGroomAsset? groom)
    {
        if (wardrobeEditor is { State.Hair: { } hair } && (groom is null || groom.IsValid))
            SetWardrobeChoice(WardrobeSlot.Hair, hair with { Groom = groom });
    }

    private void ChooseWardrobeGroom()
    {
        if (wardrobeEditor is not { State.Hair: { } hair } || busy || closing || viewportFailed)
            return;

        using var dialog = new Form { Text = "设置 UE Groom", ClientSize = new Size(638, 326),
            AutoScaleMode = AutoScaleMode.Dpi, FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false };
        StudioStyle.Dialog(dialog);
        var selected = hair.Groom;
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16) };
        var groom = new TextBox { Text = selected?.Groom ?? "", AccessibleName = "Groom 资产引用",
            Dock = DockStyle.Top, MaxLength = 640 };
        var source = new TextBox { Text = selected?.SourceMesh ?? "", AccessibleName = "源头部骨骼网格引用",
            Dock = DockStyle.Top, MaxLength = 640 };
        var section = new NumericUpDown { Value = selected?.MatchingSection ?? 0, Maximum = UnrealGroomAsset.MaximumSection,
            Width = 70, AccessibleName = "绑定网格区段" };
        foreach (Control field in new Control[] { groom, source, section })
            StudioStyle.Input(field);

        content.Controls.Add(StudioStyle.Heading("离线 Groom 交接"));
        var hint = StudioStyle.Label("从目标 UE 项目的内容浏览器复制 Groom 引用。装配时会为当前头部生成绑定。\nHuman鸭 继续显示已穿戴的本地发型，可在这里预览、染色和调整渐变。", StudioStyle.Muted);
        hint.Margin = new Padding(0, 4, 0, 8);
        content.Controls.Add(hint);
        AddField("Groom 资产引用", groom);
        AddField("源头部骨骼网格引用（可选）", source);
        AddField("匹配网格区段", section);
        var feedback = StudioStyle.Label("", StudioStyle.Muted);
        feedback.Margin = new Padding(0, 4, 0, 6);
        content.Controls.Add(feedback);
        var useLocal = StudioStyle.Button("填入本机 MetaHuman 长直发");
        var unlink = StudioStyle.Button("清除关联");
        var confirm = StudioStyle.Button("保存关联", primary: true);
        var cancel = StudioStyle.Button("取消");
        confirm.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        unlink.Enabled = selected is not null;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([confirm, cancel, useLocal, unlink]);
        content.Controls.Add(actions);
        dialog.Controls.Add(content);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;

        bool clear = false;
        useLocal.Click += (_, _) =>
        {
            groom.Text = UnrealGroomAsset.LocalLongStraight;
            source.Text = UnrealGroomAsset.LocalGroomSourceHead;
            section.Value = 0;
        };
        unlink.Click += (_, _) => { clear = true; dialog.DialogResult = DialogResult.OK; };
        groom.TextChanged += (_, _) => Refresh();
        source.TextChanged += (_, _) => Refresh();
        Refresh();
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        if (clear)
            SetWardrobeGroom(null);
        else if (UnrealAssetReference.Normalize(groom.Text) is { } path)
            SetWardrobeGroom(new(path, UnrealAssetReference.Normalize(source.Text), (int)section.Value));

        void AddField(string label, Control control)
        {
            content.Controls.Add(StudioStyle.Label(label, StudioStyle.Text));
            content.Controls.Add(control);
        }

        void Refresh()
        {
            confirm.Enabled = UnrealAssetReference.Normalize(groom.Text) is not null &&
                (string.IsNullOrWhiteSpace(source.Text) || UnrealAssetReference.Normalize(source.Text) is not null);
            feedback.Text = confirm.Enabled ? "将随人物库和 UE 角色包保存关联。" : "请输入 /Game/目录/资产.资产 形式的对象引用。";
        }
    }
}
