namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly SemaphoreSlim skinDecoding = new(1, 1);

    private void WireSkinLibrary()
    {
        var shelf = surfaceEditPanel.SkinShelf;
        shelf.Library = characterLibrary.Skins;
        shelf.Import += folder => _ = OpenSkinImportAsync(folder);
        shelf.Trial += (pack, keys) => _ = TrySkinPackAsync(pack, keys);
    }

    private async Task OpenSkinImportAsync(string? folder)
    {
        if (surfaceEditor is not {} editor || busy || closing) return;
        if (folder is null)
        {
            using var choose = new FolderBrowserDialog { Description = "选择包含头部、身体或表情贴图的文件夹", UseDescriptionForTitle = true };
            if (choose.ShowDialog(this) != DialogResult.OK) return;
            folder = choose.SelectedPath;
        }
        try
        {
            using var dialog = new SkinPackImportDialog(folder);
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await ImportSkinPackAsync(editor, dialog.PackName, dialog.Tags, dialog.IncludeTone, dialog.Mapping, dialog.Cavity);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { surfaceEditPanel.SkinShelf.Notice(e.Message, true); }
    }

    private async Task<SkinPack?> ImportSkinPackAsync(SurfaceEditor editor, string name, string tags, bool includeTone,
        IReadOnlyDictionary<string, string> mapping, IReadOnlyDictionary<string, MaterialCavityEncoding> cavity)
    {
        using var job = new CancellationTokenSource();
        BeginOperation(job, "导入皮肤套装", keepLiveUnreal: true);
        try
        {
            var tone = includeTone ? SkinTone.From(editor.State.Skin ?? SkinAppearance.Default) : null;
            var pack = await Task.Run(() => characterLibrary.Skins.Import(name, tags, tone, mapping, cavity, maps =>
            {
                job.Token.ThrowIfCancellationRequested();
                bool bodyOnly = maps.Face is null && maps.Body is not null && !maps.HasExpression;
                if (bodyOnly && editor.Character is null) return FusionPresetThumbnails.SwatchCover(maps.Textures().First());
                var head = editor.Head.EvaluateNeutralWithoutWardrobe();
                var skin = tone?.Apply(SkinAppearance.Default);
                head = editor.Head.WithSurface(head, skin is null ? null : new SurfaceAppearance(Skin: skin));
                head = editor.Head.WithMaterialMaps(head, maps);
                var view = bodyOnly ? editor.Character!.WithBodyAppearance(editor.Character.NeutralBody, head.Surface, maps) : head;
                return FusionPresetThumbnails.SkinCover(view, bodyOnly, CreateFitScratch, job.Token);
            }, job.Token), job.Token);
            if (!closing) await surfaceEditPanel.SkinShelf.ReloadAsync(pack.Id);
            return pack;
        }
        catch (OperationCanceledException) { if (!closing) surfaceEditPanel.SkinShelf.Notice("已取消导入"); }
        catch (Exception e) { if (!closing) surfaceEditPanel.SkinShelf.Notice(e.Message, true); }
        finally { EndOperation(); }
        return null;
    }

    private async Task TrySkinPackAsync(SkinPack pack, HashSet<string> keys)
    {
        if (surfaceEditor is not { GestureStart: null } editor || surfaceEditPanel.Page != SurfacePage.Skin || busy || closing) return;
        editor.SkinLoad?.Cancel();
        using var current = new CancellationTokenSource();
        editor.SkinLoad = current;
        editor.TrialPage = SurfacePage.Skin;
        var baseline = editor.TrialBase ?? editor.Current;
        var maps = editor.Head.MaterialMaps;
        var shelf = surfaceEditPanel.SkinShelf;
        shelf.Notice("正在读取「" + pack.Name + "」…");
        DisplaySurfaceState(editor);
        try
        {
            await skinDecoding.WaitAsync(current.Token);
            MaterialEditLook next;
            try
            {
                next = await Task.Run(() => characterLibrary.Skins.Fit(pack, keys, editor.Character is not null, baseline, maps, current.Token), current.Token);
            }
            finally { skinDecoding.Release(); }
            current.Token.ThrowIfCancellationRequested();
            if (surfaceEditor != editor || busy || closing || surfaceEditPanel.Page != SurfacePage.Skin) return;
            editor.SkinLoad = null;
            editor.TrialBase ??= baseline;
            editor.Comparing = false;
            editor.Current = next;
            shelf.Notice("正在试用「" + pack.Name + "」");
            await RequestSurfacePreview(editor, 0);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (editor.SkinLoad == current && surfaceEditor == editor && !closing) shelf.Notice(error.Message, true);
        }
        finally
        {
            if (editor.SkinLoad == current)
            {
                editor.SkinLoad = null;
                if (surfaceEditor == editor && !closing) DisplaySurfaceState(editor);
            }
        }
    }

    private static void TrimSkinHistory(SurfaceEditor editor)
    {
        if (!editor.Undo.Any(s => s.Maps is not null) && !editor.Redo.Any(s => s.Maps is not null)) return;
        var shared = new HashSet<MaterialTexture>(ReferenceEqualityComparer.Instance);
        foreach (var maps in new[] { editor.Head.MaterialMaps, editor.Current.Maps, editor.TrialBase?.Maps })
            if (maps is not null) shared.UnionWith(maps.Textures());
        long extra = 0;
        Trim(editor.Undo);
        Trim(editor.Redo);
        void Trim(Stack<MaterialEditLook> history)
        {
            int keep = 0;
            foreach (var look in history)
            {
                if (look.Maps is not null)
                    foreach (var map in look.Maps.Textures())
                        if (shared.Add(map)) extra += (long)map.Encoded.Length + map.Rgba.Length;
                if (extra > TextureHistoryBudget) break;
                keep++;
            }
            if (keep == history.Count) return;
            var recent = history.Take(keep).Reverse().ToArray();
            history.Clear();
            foreach (var state in recent) history.Push(state);
        }
    }
}
