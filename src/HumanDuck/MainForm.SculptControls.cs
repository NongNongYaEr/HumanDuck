using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private enum NavigationGesture { None, Orbit, Pan, Zoom, Light }
    private readonly ToolStripDropDownButton sculptViewMenu = new("雕刻视图") { Available = false, Name = "sculptViewMenu" };
    private readonly List<SculptBrush> recentSculptBrushes = [];
    private SculptKeymap sculptKeymap = new();
    private string? sculptKeymapPath;
    private ContextMenuStrip? sculptPopup;
    private NavigationGesture navigationGesture;
    private Panel? navigationSurface;
    private Camera? sculptFreeCamera;
    private (Vector3 Min, Vector3 Max)? sculptLastStroke;
    private bool sculptBoxReady;
    private Panel? sculptBoxSurface;
    private Point sculptBoxStart, sculptBoxEnd;
    private bool sculptOverlaysVisible = true;
    private bool sculptControlsActive;
    private ViewportLighting? sculptClayLighting;
    private MouseEventArgs? handledSculptPress;

    private bool BlenderSculptNavigation => sculptSession is not null && sculptKeymap.Blender;
    private bool CanRunSculptCommand => sculptSession is not null && !busy && !uploading && !dragging &&
        !SculptStrokeActive && !SculptMaskSelectionActive && !closing && !IsTextEditing();
    private bool HasSculptViewportFocus => CharacterToolInputSurface.ContainsFocus ||
        CharacterToolInputSurface.Visible && CharacterToolInputSurface.RectangleToScreen(CharacterToolInputSurface.ClientRectangle)
            .Contains(Cursor.Position) ||
        sculptToolShelf.ContainsFocus || sculptToolShelf.Visible &&
            sculptToolShelf.RectangleToScreen(sculptToolShelf.ClientRectangle).Contains(Cursor.Position) ||
        liveUnrealOverlay is { DirectInput: true, ContainsFocus: true };

    private void WireSculptControls()
    {
        if (errorSink is null)
            sculptKeymapPath = Path.Combine(WorkspacePaths.UserData, "sculpt-keymap.json");
        sculptKeymap = errorSink is null ? SculptKeymap.Load(sculptKeymapPath) : new SculptKeymap { Blender = false };
        sculptPanel.BrushShelfRequested += anchor => ShowSculptBrushShelf(anchor);
        WireSculptToolShelf();
        WireSculptDisplay();
        viewportLayout.SculptAxisRequested += view =>
        {
            if (!CanRunSculptCommand)
                return;
            sculptFreeCamera ??= camera;
            SetSculptCamera(camera.Align(view));
        };
        viewportLayout.SculptProjectionRequested += () => RunSculptCommand(SculptCommand.Projection);
        sculptViewMenu.DropDownOpening += (_, _) => PopulateSculptViewMenu();
        Deactivate += (_, _) =>
        {
            SetSculptShelfKeys(SculptShelfKeys.None);
            CancelSculptModal();
            if (SculptStrokeActive)
                FinishSculptStroke(commit: false);
            CancelSculptMaskSelection();
            if (navigationSurface is { } surface)
                surface.Capture = false;
        };
        Disposed += (_, _) => sculptPopup?.Dispose();
    }

    private void UpdateSculptControlState()
    {
        bool active = sculptSession is not null;
        sculptViewMenu.Available = active;
        sculptViewMenu.Enabled = active && !busy && !SculptStrokeActive;
        UpdateSculptDisplayMenu();
        info.Text = BlenderSculptNavigation
            ? "左键雕刻 · 中键环绕 · Shift+中键平移 · Ctrl+中键/滚轮缩放"
            : Hint;
        focus.ToolTipText = active && sculptKeymap.Blender ? "取景上一笔（小键盘 .）" : "重新取景（F）";
        if (!active)
        {
            sculptLastStroke = null;
            sculptFreeCamera = null;
            sculptClayLighting = null;
            CancelSculptModal();
        }
        UpdateSculptShelfVisibility();
        if (sculptControlsActive != active)
        {
            sculptControlsActive = active;
            UpdateViewportOverlays();
        }
    }

    private void PopulateSculptViewMenu()
    {
        foreach (ToolStripItem item in sculptViewMenu.DropDownItems.Cast<ToolStripItem>().ToArray())
            item.Dispose();
        AddCommands(sculptViewMenu.DropDownItems,
            [SculptCommand.Front, SculptCommand.Back, SculptCommand.Left, SculptCommand.Right,
                SculptCommand.Top, SculptCommand.Bottom, SculptCommand.Opposite, SculptCommand.Projection,
                SculptCommand.FrameAll, SculptCommand.FrameStroke, SculptCommand.FrameBox, SculptCommand.Isolate]);
        var free = new ToolStripMenuItem("恢复自由机位") { Enabled = sculptFreeCamera.HasValue };
        free.Click += (_, _) =>
        {
            if (sculptFreeCamera is not { } previous)
                return;
            sculptFreeCamera = null;
            SetSculptCamera(previous);
        };
        sculptViewMenu.DropDownItems.Add(free);
        sculptViewMenu.DropDownItems.Add(new ToolStripSeparator());
        AddCommands(sculptViewMenu.DropDownItems, [SculptCommand.Display, SculptCommand.Toolbar, SculptCommand.BrushShelf,
            SculptCommand.BrushSettings, SculptCommand.Favorites]);
        var preferences = new ToolStripMenuItem("键位与导航…");
        preferences.Click += (_, _) => EditSculptKeymap();
        sculptViewMenu.DropDownItems.Add(preferences);
        StyleMenu(sculptViewMenu);
    }

    private void AddCommands(ToolStripItemCollection items, IEnumerable<SculptCommand> commands)
    {
        foreach (var command in commands)
        {
            var binding = sculptKeymap.Definition(command);
            var item = new ToolStripMenuItem(binding.Label)
            {
                ShortcutKeyDisplayString = SculptShortcut(command),
                Enabled = command != SculptCommand.Projection || CanUseAdvancedViewportCamera
            };
            item.Click += (_, _) => RunSculptCommand(command);
            items.Add(item);
        }
    }

    private bool TryHandleSculptCommand(Keys key)
    {
        if (sculptSession is null)
            return false;
        if (key == Keys.Escape && sculptToolShelf.CanCloseFocusedEditor)
        {
            CloseSculptShelfEditor();
            return true;
        }
        if (IsTextEditing())
            return false;
        if (key == Keys.Escape)
        {
            if (CancelSculptModal())
                return true;
            if (CancelSculptMaskSelection())
                return true;
            if (sculptShelfKeys != SculptShelfKeys.None)
            {
                SetSculptShelfKeys(SculptShelfKeys.None);
                return true;
            }
            if (CloseSculptShelfEditor())
                return true;
        }
        if (sculptAdjustment is not null && key == Keys.Enter)
        {
            EndSculptAdjustment(commit: true);
            return true;
        }
        if (sculptAdjustment is not null)
            return true;
        if (TryHandleSculptShelfKey(key))
            return true;
        if (!sculptKeymap.TryGetCommand(key, out var command))
            return BlenderSculptNavigation && key == Keys.F && HasSculptViewportFocus;
        if (!CanRunSculptCommand || sculptKeymap.Blender && !HasSculptViewportFocus)
            return BlenderSculptNavigation && key == Keys.F;
        RunSculptCommand(command);
        return true;
    }

    private void RunSculptCommand(SculptCommand command)
    {
        if (sculptSession is not { } editor || busy || uploading || SculptStrokeActive || dragging ||
            navigationGesture != NavigationGesture.None)
            return;
        var surface = CharacterToolInputSurface;
        Point point = surface.PointToClient(Cursor.Position);
        Point? location = surface.ClientRectangle.Contains(point) ? point : null;
        switch (command)
        {
            case SculptCommand.Radius:
            case SculptCommand.Strength:
                BeginSculptAdjustment(command, location);
                break;
            case SculptCommand.Smaller:
            case SculptCommand.Larger:
                if (sculptPanel.CanAdjustRadius)
                {
                    decimal step = sculptKeymap.Blender ? 1 / .9m : 1.12m;
                    decimal scale = command == SculptCommand.Smaller ? 1 / step : step;
                    sculptPanel.SetCurrentRadius(Math.Round(sculptPanel.CurrentRadius * scale, 1));
                }
                break;
            case SculptCommand.QuickClay:
                if (sculptResultPreview)
                    SelectSculptDisplay(true, sculptWireVisible);
                else
                    sculptPanel.ToggleQuickClay();
                break;
            case SculptCommand.InvertMask:
            case SculptCommand.ClearMask:
                TryHandleSculptFaceSetShortcut(sculptKeymap.Definition(command).Blender, location);
                break;
            case SculptCommand.Display: ShowSculptDisplayMenu(); break;
            case SculptCommand.Wireframe: SetSculptWireframe(); break;
            case SculptCommand.Overlays:
                sculptOverlaysVisible = !sculptOverlaysVisible;
                UpdateViewportOverlays();
                Draw();
                break;
            case SculptCommand.Favorites:
                var favorites = CreateSculptPopup();
                AddCommands(favorites.Items, sculptKeymap.Favorites.Distinct());
                var edit = new ToolStripMenuItem("设置常用操作…");
                edit.Click += (_, _) => EditSculptKeymap();
                favorites.Items.Add(edit);
                ShowSculptPopup(favorites);
                break;
            case SculptCommand.Search: SearchSculptCommands(); break;
            case SculptCommand.BrushShelf: BeginSculptShelfKeys(SculptShelfKeys.Brushes); break;
            case SculptCommand.BrushSettings: BeginSculptShelfKeys(SculptShelfKeys.Parameters); break;
            case SculptCommand.Stabilizer:
                if (sculptPanel.ShelfParameterEnabled(SculptCommand.StabilizerDistance))
                    sculptPanel.ToggleStabilizer();
                break;
            case SculptCommand.Toolbar:
                sculptShelfCollapsed = !sculptShelfCollapsed;
                UpdateSculptShelfVisibility();
                surface.Focus();
                break;
            case SculptCommand.FrameAll:
                if (worker is { } active)
                    SetSculptCamera(camera.FrameBounds(active.VisibleScene.Minimum, active.VisibleScene.Maximum, ViewSize));
                break;
            case SculptCommand.FrameStroke:
                if (sculptKeymap.Blender && sculptLastStroke is { } last)
                    SetSculptCamera(camera.FrameBounds(last.Min, last.Max, ViewSize) with { Radius = camera.Radius });
                else
                    FrameSculptArea(editor);
                break;
            case SculptCommand.FrameBox:
                sculptBoxReady = true;
                surface.Focus();
                surface.Cursor = Cursors.Cross;
                sculptPanel.SetMessage("拖框选择取景范围，Esc 取消。");
                break;
            case SculptCommand.Projection:
                if (CanUseAdvancedViewportCamera)
                    SetSculptCamera(camera.ToggleProjection(ViewSize));
                else
                    sculptPanel.SetMessage("当前 UE 运行时支持透视。");
                break;
            case SculptCommand.Front:
            case SculptCommand.Back:
            case SculptCommand.Left:
            case SculptCommand.Right:
            case SculptCommand.Top:
            case SculptCommand.Bottom:
                sculptFreeCamera ??= camera;
                SetSculptCamera(camera.Align(command switch
                {
                    SculptCommand.Front => CameraView.Front, SculptCommand.Back => CameraView.Back,
                    SculptCommand.Left => CameraView.Left, SculptCommand.Right => CameraView.Right,
                    SculptCommand.Top => CameraView.Top, _ => CameraView.Bottom
                }));
                break;
            case SculptCommand.Opposite: SetSculptCamera(camera.Opposite()); break;
            case SculptCommand.OrbitLeft: SetSculptCamera(camera.StepOrbit(-15, 0)); break;
            case SculptCommand.OrbitRight: SetSculptCamera(camera.StepOrbit(15, 0)); break;
            case SculptCommand.OrbitUp: SetSculptCamera(camera.StepOrbit(0, 15)); break;
            case SculptCommand.OrbitDown: SetSculptCamera(camera.StepOrbit(0, -15)); break;
            case SculptCommand.Isolate:
            case SculptCommand.FaceSets:
            case SculptCommand.AutoMask:
            case SculptCommand.MaskMenu:
            case SculptCommand.BoxMask:
            case SculptCommand.HideFaceSet:
            case SculptCommand.IsolateFaceSet:
            case SculptCommand.ShowFaceSets:
                TryHandleSculptFaceSetShortcut(sculptKeymap.Definition(command).Blender, location);
                break;
            default:
                if (SculptCommandBrush(command) is { } brush)
                    SelectSculptLibraryBrush(brush);
                else if (SculptShelfCatalog.Parameters.Any(parameter => parameter.Command == command))
                    RunSculptShelfParameter(command);
                break;
        }
    }

    private static SculptBrush? SculptCommandBrush(SculptCommand command) =>
        SculptShelfCatalog.Brushes.Where(entry => entry.Command == command).Select(entry => (SculptBrush?)entry.Type).FirstOrDefault();

    private void SelectSculptLibraryBrush(SculptBrush brush, SculptMouthRegion lip = SculptMouthRegion.Auto)
    {
        if (!sculptPanel.CanSelectShelfBrush(brush))
            return;
        if (brush == SculptBrush.Roll && lip == SculptMouthRegion.Auto && sculptPanel.SelectedLip is null)
        {
            ShowSculptLipBrushMenu();
            return;
        }
        if (!sculptPanel.SelectShelfBrush(brush, lip))
            return;
        if (CharacterToolInputSurface.CanFocus)
            CharacterToolInputSurface.Focus();
        recentSculptBrushes.Remove(brush);
        recentSculptBrushes.Insert(0, brush);
        if (recentSculptBrushes.Count > 5)
            recentSculptBrushes.RemoveAt(5);
    }

    private void ShowSculptBrushShelf(Control? anchor = null)
    {
        var menu = CreateSculptPopup();
        var query = new ToolStripTextBox { AccessibleName = "搜索笔刷", ToolTipText = "输入笔刷名称" };
        menu.Items.Add(query);
        query.TextChanged += (_, _) => Populate();
        Populate();
        ShowSculptPopup(menu, anchor);

        void Populate()
        {
            while (menu.Items.Count > 1)
                menu.Items[1].Dispose();
            var filter = query.Text.Trim();
            if (filter.Length > 0)
            {
                foreach (var brush in SurfaceSculptPanel.BrushLibrary.Where(brush =>
                    SurfaceSculptPanel.BrushLabel(brush).Contains(filter, StringComparison.CurrentCultureIgnoreCase)))
                    AddBrush(menu.Items, brush);
                return;
            }
            if (recentSculptBrushes.Count > 0)
            {
                var recent = new ToolStripMenuItem("最近使用");
                foreach (var brush in recentSculptBrushes)
                    AddBrush(recent.DropDownItems, brush);
                menu.Items.Add(recent);
            }
            var groups = new (string Name, int Start, int End)[]
            {
                ("基础", 0, 4), ("绘制与修整", 4, 11), ("轮廓与形体", 11, 16), ("口部", 16, 17),
                ("局部精修", 17, SurfaceSculptPanel.BrushLibrary.Length)
            };
            foreach (var group in groups)
            {
                var item = new ToolStripMenuItem(group.Name);
                foreach (var brush in SurfaceSculptPanel.BrushLibrary[group.Start..group.End])
                    AddBrush(item.DropDownItems, brush);
                menu.Items.Add(item);
            }
        }

        void AddBrush(ToolStripItemCollection items, SculptBrush brush)
        {
            var binding = SculptKeymap.Bindings.FirstOrDefault(candidate => SculptCommandBrush(candidate.Command) == brush);
            var item = new ToolStripMenuItem(SurfaceSculptPanel.BrushLabel(brush))
            {
                Checked = sculptPanel.ShelfBrush == brush,
                Enabled = sculptPanel.CanSelectShelfBrush(brush),
                ShortcutKeyDisplayString = binding.Label is null ? "" : SculptShortcut(binding.Command)
            };
            item.Click += (_, _) => SelectSculptLibraryBrush(brush);
            items.Add(item);
        }
    }

    private void ShowSculptDisplayMenu()
    {
        var menu = CreateSculptPopup();
        AddSculptDisplayModes(menu.Items);
        menu.Items.Add(new ToolStripSeparator());
        AddDisplay("细致白模", !SculptQuickClay && viewportDisplaySettings.Material == ViewportPreviewMaterial.Clay &&
            viewportDisplaySettings.ViewMode == ViewportViewMode.Lit,
            () => ApplySculptLook(ViewportPreviewMaterial.Clay, ViewportViewMode.Lit));
        var lighting = new ToolStripMenuItem("快速白模光照");
        foreach (var (label, preset) in new[] { ("当前棚拍", (ViewportLighting?)null), ("柔光", ViewportLighting.Soft),
            ("硬侧光", ViewportLighting.Rim), ("轮廓", ViewportLighting.CreatorTextureBooth) })
        {
            var item = new ToolStripMenuItem(label) { Checked = sculptClayLighting == preset };
            item.Click += (_, _) =>
            {
                sculptClayLighting = preset;
                if (!SculptQuickClay)
                    sculptPanel.ToggleQuickClay();
                Draw();
            };
            lighting.DropDownItems.Add(item);
        }
        menu.Items.Add(lighting);
        AddDisplay("棚拍皮肤", !SculptQuickClay && !SculptBaseColor && viewportDisplaySettings.Material == ViewportPreviewMaterial.Skin &&
            viewportDisplaySettings.ViewMode == ViewportViewMode.Lit,
            () =>
            {
                ApplySculptLook(ViewportPreviewMaterial.Skin, ViewportViewMode.Lit);
            });
        if (!SupportsSculptWire && liveUnrealSession is null)
            AddDisplay("线框", !SculptQuickClay && viewportDisplaySettings.ViewMode == ViewportViewMode.Wireframe,
                () => SetSculptWireframe(toggle: false));
        AddDisplay("覆盖层", sculptOverlaysVisible, () => RunSculptCommand(SculptCommand.Overlays));
        ShowSculptPopup(menu);

        void AddDisplay(string label, bool selected, Action action)
        {
            var item = new ToolStripMenuItem(label) { Checked = selected };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private void SetSculptWireframe(bool toggle = true)
    {
        if (liveUnrealSession is not null) return;
        sculptResultPreview = false;
        if (SupportsSculptWire)
        {
            sculptWireVisible = !toggle || !sculptWireVisible;
            UpdateSculptDisplay();
            return;
        }
        if (SculptQuickClay)
            sculptPanel.ToggleQuickClay();
        bool lit = toggle && viewportDisplaySettings.ViewMode == ViewportViewMode.Wireframe;
        ApplyViewportDisplay(viewportDisplaySettings with { ViewMode = lit ? ViewportViewMode.Lit : ViewportViewMode.Wireframe });
    }

    private void ApplySculptLook(ViewportPreviewMaterial material, ViewportViewMode mode)
    {
        sculptResultPreview = false;
        sculptBaseColor = false;
        if (SculptQuickClay)
            sculptPanel.ToggleQuickClay();
        ApplyViewportDisplay(viewportDisplaySettings with { Material = material, ViewMode = mode });
    }

    private ViewportLight SculptPreviewLighting => SculptQuickClay && sculptClayLighting is { } preset
        ? viewportLighting with { Preset = preset } : viewportLighting;

    private ContextMenuStrip CreateSculptPopup()
    {
        sculptPopup?.Dispose();
        return sculptPopup = new ContextMenuStrip { Renderer = StudioStyle.Renderer, ForeColor = StudioStyle.Text };
    }

    private void ShowSculptPopup(ContextMenuStrip menu, Control? anchor = null)
    {
        foreach (var item in menu.Items.OfType<ToolStripDropDownItem>())
            StyleMenu(item);
        if (anchor is not null)
            menu.Show(anchor, new Point(0, anchor.Height));
        else
            menu.Show(Cursor.Position);
    }

    private void SearchSculptCommands()
    {
        var menu = CreateSculptPopup();
        var query = new ToolStripTextBox { AccessibleName = "搜索雕刻命令" };
        menu.Items.Add(query);
        query.TextChanged += (_, _) => RefreshMatches();
        menu.Opened += (_, _) => query.Focus();
        RefreshMatches();
        ShowSculptPopup(menu);

        void RefreshMatches()
        {
            while (menu.Items.Count > 1)
                menu.Items[1].Dispose();
            AddCommands(menu.Items, SculptKeymap.Bindings
                .Where(binding => binding.Label.Contains(query.Text, StringComparison.CurrentCultureIgnoreCase))
                .Take(9).Select(binding => binding.Command));
        }
    }

    private void SetSculptCamera(Camera next)
    {
        camera = next;
        if (sculptSession is { } editor)
            editor.Cursor = null;
        UpdateViewportFraming();
        Draw();
    }

    private void SaveSculptControls()
    {
        if (sculptKeymapPath is null)
            return;
        try { sculptKeymap.Save(sculptKeymapPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            sculptPanel.SetMessage(error.Message, error: true);
        }
    }

    private void EditSculptKeymap()
    {
        using var dialog = new SculptKeymapDialog(sculptKeymap);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        sculptKeymap = dialog.Keymap;
        SaveSculptControls();
        UpdateSculptControlState();
        UpdateViewportOverlays();
        CharacterToolInputSurface.Focus();
    }
}
