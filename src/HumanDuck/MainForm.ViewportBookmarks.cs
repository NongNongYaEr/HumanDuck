namespace HumanDuck;

internal sealed partial class MainForm
{
    private const int ViewportBookmarkCount = 4;
    private readonly record struct ViewportCameraBookmark(Camera Camera, CharacterViewportFrame? Framing);

    private ViewportCameraBookmark?[] viewportBookmarks = new ViewportCameraBookmark?[ViewportBookmarkCount];
    private readonly ToolStripMenuItem viewportBookmarkMenu = new("机位书签") { Name = "viewportBookmarks" };
    private readonly ToolStripMenuItem[] viewportBookmarkSlots = new ToolStripMenuItem[ViewportBookmarkCount];

    private void WireViewportBookmarks()
    {
        for (int index = 0; index < viewportBookmarkSlots.Length; index++)
        {
            int slot = index;
            int number = slot + 1;
            var item = new ToolStripMenuItem { Name = $"viewportBookmark{number}" };
            var save = new ToolStripMenuItem("保存当前机位") { Name = $"viewportBookmarkSave{number}",
                ShortcutKeyDisplayString = $"Ctrl+{number}" };
            var recall = new ToolStripMenuItem("回到该机位") { Name = $"viewportBookmarkRecall{number}",
                ShortcutKeyDisplayString = $"{number}" };
            save.Click += (_, _) => SaveViewportBookmark(slot);
            recall.Click += (_, _) => RecallViewportBookmark(slot);
            item.DropDownItems.AddRange([save, recall]);
            viewportBookmarkSlots[index] = item;
            viewportBookmarkMenu.DropDownItems.Add(item);
        }
        viewportBookmarkMenu.DropDownOpening += (_, _) => RefreshViewportBookmarkMenu();
        RefreshViewportBookmarkMenu();
    }

    private bool HandleViewportBookmarkKey(Keys keyData)
    {
        int slot = (int)(keyData & Keys.KeyCode) - (int)Keys.D1;
        if ((uint)slot >= ViewportBookmarkCount || IsTextEditing())
            return false;
        return (keyData & Keys.Modifiers) switch
        {
            Keys.Control => SaveViewportBookmark(slot),
            Keys.None => RecallViewportBookmark(slot),
            _ => false
        };
    }

    private bool CanUseViewportBookmarks => CanFrameViewport && !dragging && headLandmarkPress is null;

    private bool SaveViewportBookmark(int slot)
    {
        if (!CanUseViewportBookmarks)
            return false;
        viewportBookmarks[slot] = new(camera, camera == lastViewportFrameCamera ? lastViewportFrame : null);
        RefreshViewportBookmarkMenu();
        status.Text = $"已保存机位 · {slot + 1}";
        return true;
    }

    private bool RecallViewportBookmark(int slot)
    {
        if (!CanUseViewportBookmarks || viewportBookmarks[slot] is not { } bookmark)
            return false;
        viewportLens = bookmark.Camera.Lens.WithClipping(viewportLens.Clipping);
        camera = bookmark.Camera with { Lens = viewportLens };
        lastViewportFrame = bookmark.Framing;
        lastViewportFrameCamera = camera;
        viewportLensPanel.ShowLens(viewportLens, ViewSize, camera.ClipPlanes);
        UpdateViewportFraming();
        Draw();
        status.Text = $"已回到机位 · {slot + 1}";
        return true;
    }

    private void RestoreViewportBookmarks(ViewportCameraBookmark?[]? stored = null)
    {
        viewportBookmarks = stored?.ToArray() ?? new ViewportCameraBookmark?[ViewportBookmarkCount];
        RefreshViewportBookmarkMenu();
    }

    private void RefreshViewportBookmarkMenu()
    {
        for (int index = 0; index < viewportBookmarkSlots.Length; index++)
        {
            var item = viewportBookmarkSlots[index];
            bool saved = viewportBookmarks[index].HasValue;
            item.Text = $"{index + 1} · {(saved ? "已保存" : "未保存")}";
            item.DropDownItems[0].Enabled = CanUseViewportBookmarks;
            item.DropDownItems[1].Enabled = CanUseViewportBookmarks && saved;
        }
    }
}
