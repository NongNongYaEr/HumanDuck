namespace HumanDuck;

internal sealed partial class MainForm
{
    private void DisplayNativeOutfitPreviewState(WardrobeEditor editor)
    {
        var outfit = editor.State.UnrealOutfit;
        var cache = editor.Head.NativeOutfitPreview;
        var request = editor.Character is { } character && cache?.Prepared.IsForBody(character.Body) == true
            ? cache.Prepared.Select(outfit) : null;
        wardrobeEditPanel.SetNativeOutfitThumbnail(cache?.Archive.Descriptor.Sha256, request);
        string? recommendation = OutfitSizeRecommendation(editor, outfit?.Asset);
        if (editor.PreparingOutfit)
        {
            wardrobeEditPanel.SetOutfitPreviewState(WardrobeOutfitPreviewState.Preparing, canRequest: false);
            wardrobeEditPanel.SetOutfitPreviewSizes(recommendation, null);
            return;
        }
        if (editor.Character is null || NativeOutfitPreviewFitKey.For(outfit) is null)
        {
            wardrobeEditPanel.SetOutfitPreviewState(WardrobeOutfitPreviewState.Unavailable, canRequest: false,
                message: outfit is { AuthoredCloth: true } ? "实时模拟布料可在 UE 装配后预览。" :
                    "请在套装设置中读取 UE 衣橱项的公开颜色。");
            wardrobeEditPanel.SetOutfitPreviewSizes(null, null);
            return;
        }
        bool ready = request is not null;
        var state = ready ? WardrobeOutfitPreviewState.Ready :
            editor.PreparedOutfitPreview is not null || editor.OriginalOutfitPreview is not null ? WardrobeOutfitPreviewState.Stale :
            WardrobeOutfitPreviewState.NotPrepared;
        wardrobeEditPanel.SetOutfitPreviewState(state, canRequest: !busy && !closing && !viewportFailed,
            message: editor.OutfitPreviewMessage);
        wardrobeEditPanel.SetOutfitPreviewSizes(recommendation, ready ? cache!.Archive.FittedSize : null);
    }

    private static string? OutfitSizeRecommendation(WardrobeEditor editor, string? asset)
    {
        if (asset is null || editor.Character is not { } character)
            return null;
        return From(editor.Head.NativeOutfitPreview) ?? From(editor.PreparedOutfitPreview) ?? From(editor.OriginalOutfitPreview);

        string? From(DnaDocument.NativeOutfitState? state) => state is not null && state.Prepared.IsForBody(character.Body) &&
            state.Archive.Descriptor.Fit.Outfit.Equals(asset, StringComparison.OrdinalIgnoreCase) ? state.Archive.AutomaticSize : null;
    }

    private void RequestNativeOutfitPreview()
    {
        if (wardrobeEditor is not { Character: { } character } editor || busy || closing || viewportFailed ||
            editor.State.UnrealOutfit is not { } outfit || NativeOutfitPreviewFitKey.For(outfit) is null)
            return;
        unrealTarget ??= UnrealCharacterTransfer.ReadTarget();
        if (unrealTarget is not { IsAvailable: true } && !SelectUnrealTarget())
            return;
        if (unrealTarget is { IsAvailable: true } target)
            operationTask = PrepareNativeOutfitPreviewAsync(editor, character.Body, outfit, target);
    }

    private async Task PrepareNativeOutfitPreviewAsync(WardrobeEditor editor, DnaDocument body, UnrealOutfitAsset outfit,
        UnrealTarget target)
    {
        using var current = new CancellationTokenSource();
        editor.PreparingOutfit = true;
        editor.OutfitPreviewMessage = null;
        BeginOperation(current, "正在隔离 UE 中拟合套装预览", keepLiveUnreal: true);
        bool repaint = false;
        try
        {
            await StopWardrobePreviewAsync();
            var archive = await UnrealOutfitPreview.FitAsync(target, editor.Head, body, outfit, current.Token);
            var prepared = await Task.Run(() => editor.Head.CreateNativeOutfitPreview(body, outfit, archive, current.Token),
                current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (closing || viewportFailed || !ReferenceEquals(wardrobeEditor, editor) ||
                !ReferenceEquals(dna, editor.Head) || !ReferenceEquals(wholeCharacter?.Body, body) || editor.State.UnrealOutfit != outfit)
                return;
            editor.PreparedOutfitPreview = prepared;
            editor.SelectOutfitPreview();
            editor.Rendered = null;
            repaint = true;
            status.Text = "套装已拟合 · 更新当前整人预览";
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            editor.OutfitPreviewMessage = "已取消拟合。";
            status.Text = "已取消套装预览";
        }
        catch (Exception error)
        {
            editor.OutfitPreviewMessage = error.Message;
            status.Text = "套装拟合失败 · 可在衣橱面板查看原因";
        }
        finally
        {
            editor.PreparingOutfit = false;
            EndOperation();
            if (!closing && ReferenceEquals(wardrobeEditor, editor))
                DisplayWardrobeState(editor);
        }
        if (repaint && !closing && ReferenceEquals(wardrobeEditor, editor))
            await RequestWardrobePreview(editor, 0);
    }
}
