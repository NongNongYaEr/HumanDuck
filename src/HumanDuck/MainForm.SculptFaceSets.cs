using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed partial class SculptSession
    {
        internal readonly HashSet<SculptFaceSet> HiddenHeadSets = [], HiddenBodySets = [];
        internal (SculptFaceSet? Group, bool Body)? IsolatedSet;
        internal Camera? BeforeIsolation;
        internal bool PreviewWithSculptIsolation;
        internal volatile FilteredSculptTopology? FilteredTopology;
        internal SculptScreenMaskMode MaskSelectionMode;
        internal SculptScreenMaskGesture? MaskSelection;
    }

    private enum SculptScreenMaskMode { None, Box, Lasso }

    private sealed class SculptScreenMaskGesture(Panel surface, SculptScreenMaskMode mode, SculptRegion region, Point first,
        bool subtract, Camera camera, Size size)
    {
        internal readonly Panel Surface = surface;
        internal readonly SculptScreenMaskMode Mode = mode;
        internal readonly SculptRegion Region = region;
        internal readonly bool Subtract = subtract;
        internal readonly Camera Camera = camera;
        internal readonly Size Size = size;
        internal readonly List<Point> Path = [first, first];
        internal Point First => Path[0];
        internal Point Last => Path[^1];
        internal Rectangle Bounds => Rectangle.FromLTRB(Path.Min(point => point.X), Path.Min(point => point.Y),
            Path.Max(point => point.X) + 1, Path.Max(point => point.Y) + 1);
    }

    private bool SculptMaskSelectionActive => sculptSession?.MaskSelection is not null;
    private bool SculptMaskSelectionArmed => sculptSession is { MaskSelectionMode: not SculptScreenMaskMode.None };
    private bool CanEditSculptScope => !busy && !uploading && !SculptStrokeActive && !dragging &&
        sculptSession is { Compare: false, Pose: 0, StrokeFinishing: false, MaskSelection: null } editor &&
        editor.Revision == editor.Presented;

    private bool TryHandleSculptFaceSetShortcut(Keys keys, Point? location)
    {
        if (sculptSession is not { } editor)
            return false;
        if (keys == Keys.Escape && CancelSculptMaskSelection())
            return true;
        if (!CanEditSculptScope)
            return false;

        var target = location is { } pixel ? FaceSetAt(editor, pixel) : null;
        switch (keys)
        {
            case Keys.H:
                if (target is { } hide)
                    HideSculptSet(editor, hide.Group, hide.Body);
                else
                    sculptPanel.SetMessage("将光标移到要隐藏的分区，再按 H。");
                return true;
            case Keys.Shift | Keys.H:
                if (editor.IsolatedSet is not null)
                    RestoreSculptSets(editor, all: false);
                else if (target is { } isolate)
                    IsolateSculptSet(editor, isolate.Group, isolate.Body);
                else
                    sculptPanel.SetMessage("将光标移到要隔离的分区，再按 Shift+H。");
                return true;
            case Keys.Alt | Keys.H:
                RestoreSculptSets(editor, all: true);
                return true;
            case Keys.Divide:
                if (editor.IsolatedSet is not null)
                    RestoreSculptSets(editor, all: false);
                else
                    IsolateSculptSet(editor, null, target?.Body ?? editor.BodySelected);
                return true;
            case Keys.Alt | Keys.W:
                OpenSculptScopeMenu(CharacterToolInputSurface, location, maskOnly: false);
                return true;
            case Keys.A:
                OpenSculptScopeMenu(CharacterToolInputSurface, location, maskOnly: true);
                return true;
            case Keys.Alt | Keys.A:
                OpenSculptScopeMenu(CharacterToolInputSurface, location, maskOnly: true, autoMaskOnly: true);
                return true;
            case Keys.Control | Keys.I:
                EditSculptScopeMask(editor, SculptMaskOperation.Invert);
                return true;
            case Keys.Alt | Keys.M:
                EditSculptScopeMask(editor, SculptMaskOperation.Clear);
                return true;
            case Keys.B:
                ArmSculptMaskSelection(editor, SculptScreenMaskMode.Box);
                return true;
            default:
                return false;
        }
    }

    private void OpenSculptScopes(Control source) => OpenSculptScopeMenu(source, null, maskOnly: false);

    private void OpenSculptScopeMenu(Control source, Point? location, bool maskOnly, bool autoMaskOnly = false)
    {
        if (!CanEditSculptScope || sculptSession is not { } editor)
            return;
        var target = location is { } point ? FaceSetAt(editor, point) : null;
        var menu = new ContextMenuStrip();
        if (!maskOnly)
        {
            if (target is { } hovered)
            {
                menu.Items.Add($"隐藏{SculptSetName(hovered.Group)}", null, (_, _) =>
                    HideSculptSet(editor, hovered.Group, hovered.Body));
                menu.Items.Add($"隔离{SculptSetName(hovered.Group)}", null, (_, _) =>
                    IsolateSculptSet(editor, hovered.Group, hovered.Body));
            }
            menu.Items.Add("仅看头部", null, (_, _) => IsolateSculptSet(editor, null, body: false));
            if (editor.Body is not null)
                menu.Items.Add("仅看身体", null, (_, _) => IsolateSculptSet(editor, null, body: true));
            AddRegionMenu(editor.Face, body: false);
            if (editor.Body is { } body)
                AddRegionMenu(body, body: true);
            menu.Items.Add("恢复全部", null, (_, _) => RestoreSculptSets(editor, all: true));
            var symmetry = new ToolStripMenuItem("镜像当前部位的雕刻位移");
            symmetry.Enabled = editor.Active.Tool.HasChanges;
            symmetry.DropDownItems.Add("从角色左侧复制到右侧", null, (_, _) => MirrorSculptScope(editor, fromLeft: true));
            symmetry.DropDownItems.Add("从角色右侧复制到左侧", null, (_, _) => MirrorSculptScope(editor, fromLeft: false));
            menu.Items.Add(symmetry);
            menu.Items.Add(new ToolStripSeparator());
        }
        if (!autoMaskOnly)
        {
            menu.Items.Add("框选遮罩", null, (_, _) => ArmSculptMaskSelection(editor, SculptScreenMaskMode.Box));
            menu.Items.Add("套索遮罩", null, (_, _) => ArmSculptMaskSelection(editor, SculptScreenMaskMode.Lasso));
            AddMask("扩张遮罩", SculptMaskOperation.Grow);
            AddMask("收缩遮罩", SculptMaskOperation.Shrink);
            AddMask("柔化遮罩", SculptMaskOperation.Smooth);
            AddMask("锐化遮罩", SculptMaskOperation.Sharpen);
            AddMask("反转可见区遮罩", SculptMaskOperation.Invert);
            AddMask("清除可见区遮罩", SculptMaskOperation.Clear);
            if (target is { } hovered)
                menu.Items.Add($"保护{SculptSetName(hovered.Group)}", null, (_, _) =>
                {
                    SetActiveSculptRegion(editor, hovered.Body);
                    EditSculptScopeMask(editor, SculptMaskOperation.FromFaceSet, hovered.Group);
                });
            menu.Items.Add(new ToolStripSeparator());
        }
        menu.Items.Add(new ToolStripMenuItem("自动遮罩 · 落点分区", null,
            (_, _) => sculptPanel.FaceSetOnly = !sculptPanel.FaceSetOnly) { Checked = sculptPanel.FaceSetOnly });
        menu.Items.Add(new ToolStripMenuItem("忽略遮挡（保留正面限制）", null,
            (_, _) => sculptPanel.IgnoreOcclusion = !sculptPanel.IgnoreOcclusion) { Checked = sculptPanel.IgnoreOcclusion });
        menu.BackColor = StudioStyle.Raised;
        menu.ForeColor = StudioStyle.Text;
        menu.Renderer = StudioStyle.Renderer;
        foreach (ToolStripItem item in menu.Items)
            if (item is ToolStripMenuItem dropDown)
                StyleMenu(dropDown);
        menu.Closed += (_, _) => menu.Dispose();
        var anchor = location ?? new Point(0, source.Height);
        menu.Show(source, anchor);

        void AddMask(string name, SculptMaskOperation operation) => menu.Items.Add(name, null,
            (_, _) => EditSculptScopeMask(editor, operation));

        void AddRegionMenu(SculptRegion region, bool body)
        {
            var groups = new ToolStripMenuItem(body ? "身体分区" : "头部分区");
            foreach (var group in region.Tool.SculptFaceSets())
            {
                var item = new ToolStripMenuItem(SculptSetName(group));
                item.DropDownItems.Add("隔离", null, (_, _) => IsolateSculptSet(editor, group, body));
                item.DropDownItems.Add("隐藏", null, (_, _) => HideSculptSet(editor, group, body));
                item.DropDownItems.Add("添加到遮罩", null, (_, _) =>
                {
                    SetActiveSculptRegion(editor, body);
                    EditSculptScopeMask(editor, SculptMaskOperation.FromFaceSet, group);
                });
                groups.DropDownItems.Add(item);
            }
            menu.Items.Add(groups);
        }
    }

    private (SculptFaceSet Group, bool Body)? FaceSetAt(SculptSession editor, Point pixel)
    {
        if (PickSculptTarget(editor, pixel) is not { } target ||
            !target.Region.Tool.TryPickFaceSet(camera, ViewSize, pixel, out var group))
            return null;
        return (group, target.Body);
    }

    private bool SupportsSculptSetVisibility => !RequireUnrealViewport ||
        embeddedLibrary is { SetLocalMesh: not null, SetRawMeshVisible: not null };

    private static string? SculptScopeHint(SculptSession editor) =>
        editor.IsolatedSet is { } scope
            ? $"隔离{SculptSetName(scope.Group ?? (scope.Body ? SculptFaceSet.Body : SculptFaceSet.Head))} · Alt+H 恢复"
            : editor.HiddenHeadSets.Count + editor.HiddenBodySets.Count > 0 ? "部分分区已隐藏 · Alt+H 恢复" : null;

    private void HideSculptSet(SculptSession editor, SculptFaceSet group, bool body)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession) || !SupportsSculptSetVisibility)
            return;
        var hidden = body ? editor.HiddenBodySets : editor.HiddenHeadSets;
        if (!hidden.Add(group))
            return;
        if (!ConfigureSculptSets(editor))
        {
            hidden.Remove(group);
            ConfigureSculptSets(editor);
            sculptPanel.SetMessage("已保留最后的可见分区。可先恢复其它分区。");
            return;
        }
        ChangeSculptSetPreview(editor, $"已隐藏{SculptSetName(group)} · Alt+H 恢复");
    }

    private void IsolateSculptSet(SculptSession editor, SculptFaceSet? group, bool body)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession) || !SupportsSculptSetVisibility)
            return;
        var old = editor.IsolatedSet;
        var region = body ? editor.Body : editor.Face;
        if (region is null)
            return;
        editor.IsolatedSet = (group, body);
        if (!ConfigureSculptSets(editor))
        {
            editor.IsolatedSet = old;
            ConfigureSculptSets(editor);
            sculptPanel.SetMessage("这个分区当前不可见。按 Alt+H 恢复。");
            return;
        }
        editor.BeforeIsolation ??= camera;
        if (region.Tool.TrySculptVisibleBounds(out var minimum, out var maximum))
            camera = camera.FrameBounds(minimum, maximum, ViewSize);
        SetActiveSculptRegion(editor, body);
        ChangeSculptSetPreview(editor, $"已隔离{SculptSetName(group ?? (body ? SculptFaceSet.Body : SculptFaceSet.Head))} · Alt+H 恢复");
    }

    private void RestoreSculptSets(SculptSession editor, bool all)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession))
            return;
        if (editor.IsolatedSet is null && (!all || editor.HiddenBodySets.Count == 0 && editor.HiddenHeadSets.Count == 0))
            return;
        editor.IsolatedSet = null;
        if (all)
        {
            editor.HiddenHeadSets.Clear();
            editor.HiddenBodySets.Clear();
        }
        if (editor.BeforeIsolation is { } previous)
        {
            camera = previous;
            editor.BeforeIsolation = null;
        }
        ConfigureSculptSets(editor);
        ChangeSculptSetPreview(editor, all ? "已恢复所有分区" : "已退出分区隔离");
    }

    private static bool ConfigureSculptSets(SculptSession editor)
    {
        var only = editor.IsolatedSet;
        bool head = editor.Face.Tool.ConfigureSculptVisibility(only is { Body: false } face ? face.Group : null,
            editor.HiddenHeadSets, hideRegion: only is { Body: true });
        bool body = editor.Body?.Tool.ConfigureSculptVisibility(only is { Body: true } torso ? torso.Group : null,
            editor.HiddenBodySets, hideRegion: only is { Body: false }) == true;
        return head || body;
    }

    private void ChangeSculptSetPreview(SculptSession editor, string message)
    {
        editor.Cursor = null;
        CharacterToolInputSurface.Cursor = Cursors.Default;
        RefreshSculptMask(editor);
        RequestSculptPreview(editor);
        sculptPanel.SetMessage(message);
    }

    private void EditSculptScopeMask(SculptSession editor, SculptMaskOperation operation, SculptFaceSet? group = null)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession))
            return;
        var region = editor.Active;
        if (region.Tool.EditSculptMask(operation, group))
        {
            RecordSculptAction(editor, region);
            RefreshSculptMask(editor);
        }
    }

    private void MirrorSculptScope(SculptSession editor, bool fromLeft)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession))
            return;
        var region = editor.Active;
        if (!region.Tool.CopySculptToOppositeSide(fromLeft))
        {
            sculptPanel.SetMessage("对侧没有可复制的位移，或可编辑区域受到遮罩保护。");
            return;
        }
        RecordSculptAction(editor, region);
        RefreshSculptMask(editor);
        RequestSculptPreview(editor);
    }

    private static string SculptSetName(SculptFaceSet group) => group switch
    {
        SculptFaceSet.Head => "头部",
        SculptFaceSet.Forehead => "额头与颅顶",
        SculptFaceSet.Eyelids => "眼睑周围",
        SculptFaceSet.Nose => "鼻部",
        SculptFaceSet.Cheeks => "面颊",
        SculptFaceSet.Ears => "耳部",
        SculptFaceSet.Jaw => "下颌",
        SculptFaceSet.SkullBack => "后脑",
        SculptFaceSet.UpperLip => "上唇",
        SculptFaceSet.LowerLip => "下唇",
        SculptFaceSet.MouthCorner => "嘴角",
        SculptFaceSet.InnerMouth => "口腔",
        SculptFaceSet.Neck => "颈部",
        SculptFaceSet.Body => "身体",
        SculptFaceSet.Torso => "躯干",
        SculptFaceSet.Pelvis => "骨盆",
        SculptFaceSet.Shoulders => "肩部",
        SculptFaceSet.UpperArms => "上臂",
        SculptFaceSet.Forearms => "前臂",
        SculptFaceSet.Hands => "手部",
        SculptFaceSet.Thighs => "大腿",
        SculptFaceSet.Calves => "小腿",
        SculptFaceSet.Feet => "足部",
        _ => "分区"
    };

    private void ArmSculptMaskSelection(SculptSession editor, SculptScreenMaskMode mode)
    {
        if (!CanEditSculptScope || !ReferenceEquals(editor, sculptSession))
            return;
        editor.MaskSelectionMode = mode;
        editor.Cursor = null;
        CharacterToolInputSurface.Cursor = Cursors.Cross;
        sculptPanel.SetMessage($"{(mode == SculptScreenMaskMode.Box ? "框选" : "套索")}遮罩 · 左拖添加，Ctrl 左拖擦除，Esc 取消。");
        Draw();
    }

    private bool StartSculptMaskSelection(Panel surface, MouseEventArgs e)
    {
        if (!CanEditSculptScope || sculptSession is not { } editor || editor.MaskSelectionMode == SculptScreenMaskMode.None)
            return false;
        var region = sculptPanel.SelectedMouthArea is not null ? editor.Face : editor.Active;
        if (sculptPanel.Area == SculptArea.Auto && sculptPanel.SelectedMouthArea is null &&
            PickSculptTarget(editor, e.Location) is { } target)
            region = target.Region;
        editor.MaskSelection = new(surface, editor.MaskSelectionMode, region, e.Location,
            ModifierKeys.HasFlag(Keys.Control), camera, ViewSize);
        surface.Focus();
        surface.Capture = true;
        Draw();
        return true;
    }

    private bool MoveSculptMaskSelection(Panel surface, Point point)
    {
        if (sculptSession?.MaskSelection is not { } active || active.Surface != surface)
            return false;
        if (active.Mode == SculptScreenMaskMode.Box)
            active.Path[^1] = point;
        else if (Math.Abs(active.Last.X - point.X) + Math.Abs(active.Last.Y - point.Y) >= 3)
            active.Path.Add(point);
        Draw();
        return true;
    }

    private bool EndSculptMaskSelection(Panel surface, Point point, bool commit)
    {
        if (sculptSession is not { MaskSelection: { } active } editor || surface != active.Surface)
            return false;
        editor.MaskSelection = null;
        editor.MaskSelectionMode = SculptScreenMaskMode.None;
        surface.Capture = false;
        surface.Cursor = Cursors.Default;
        if (active.Mode == SculptScreenMaskMode.Box)
            active.Path[^1] = point;
        else
            active.Path.Add(point);
        var bounds = active.Bounds;
        var region = active.Region;
        if (commit && sculptPanel.Area == SculptArea.Auto && sculptPanel.SelectedMouthArea is null &&
            PickSculptTarget(editor, active.First) is null &&
            PickSculptTarget(editor, new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2)) is { } target)
            region = target.Region;
        if (commit && active.Size == ViewSize && active.Camera == camera &&
            region.Tool.ApplyScreenMask(active.Camera, active.Size, bounds,
                active.Mode == SculptScreenMaskMode.Box ? null : [.. active.Path], active.Subtract))
        {
            SetActiveSculptRegion(editor, region == editor.Body);
            RecordSculptAction(editor, region);
            RefreshSculptMask(editor);
            sculptPanel.SetMessage(active.Subtract ? "已擦除选中可见面的遮罩" : "已遮罩选中可见面");
        }
        else
        {
            Draw();
            sculptPanel.SetMessage(commit ? "选区没有改变遮罩。" : "已取消遮罩选区。");
        }
        return true;
    }

    private bool CancelSculptMaskSelection()
    {
        if (sculptSession is not { } editor || editor.MaskSelectionMode == SculptScreenMaskMode.None)
            return false;
        if (editor.MaskSelection is { } active)
            return EndSculptMaskSelection(active.Surface, active.Last, commit: false);
        editor.MaskSelectionMode = SculptScreenMaskMode.None;
        CharacterToolInputSurface.Cursor = Cursors.Default;
        sculptPanel.SetMessage("已取消遮罩选区。");
        Draw();
        return true;
    }

    private ViewportGuideSegment[]? SculptMaskSelectionGuides()
    {
        if (sculptSession?.MaskSelection is not { } active)
            return null;
        Point[] points = active.Mode == SculptScreenMaskMode.Box
            ? [active.First, new(active.Last.X, active.First.Y), active.Last, new(active.First.X, active.Last.Y)]
            : [.. active.Path];
        var centre = new Point(active.Size.Width / 2, active.Size.Height / 2);
        var guides = new ViewportGuideSegment[points.Length];
        for (int i = 0, previous = points.Length - 1; i < points.Length; previous = i++)
            guides[i] = new(Unproject(points[previous]), Unproject(points[i]));
        return guides;

        Vector3 Unproject(Point p) => active.Camera.Target + active.Camera.DragOnPlane(active.Camera.Target,
            new(p.X - centre.X, p.Y - centre.Y), active.Size);
    }

    private sealed record FilteredSculptTopology(uint[] SourceIndices, MeshPart[] SourceParts, bool[]? FaceVisibility,
        bool[]? BodyVisibility, uint[] Indices, MeshPart[] Parts);

    private static Scene BuildFilteredSculptPreview(SculptSession editor, Scene full, bool[]? face, bool[]? body)
    {
        // A stroke changes positions. Visibility and source topology are replaced when their contents change.
        var topology = editor.FilteredTopology;
        if (topology is null || topology.FaceVisibility != face || topology.BodyVisibility != body ||
            (topology.SourceParts != full.Parts && !topology.SourceParts.AsSpan().SequenceEqual(full.Parts)) ||
            (topology.SourceIndices != full.Indices && !topology.SourceIndices.AsSpan().SequenceEqual(full.Indices)))
        {
            topology = FilterSculptTopology(editor, full, face, body);
            editor.FilteredTopology = topology;
        }
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (uint index in topology.Indices)
        {
            var position = full.Vertices[index].Position;
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
        }
        return full with
        {
            Indices = topology.Indices, Parts = topology.Parts, LashMaterial = null, CreatorBrowCards = null,
            WardrobeLayers = [], NativeOutfitLayer = null, NativeOutfitRequest = null,
            Minimum = float.IsFinite(minimum.X) ? minimum : full.Minimum,
            Maximum = float.IsFinite(maximum.X) ? maximum : full.Maximum
        };
    }

    private static FilteredSculptTopology FilterSculptTopology(SculptSession editor, Scene full, bool[]? face, bool[]? body)
    {
        var slices = new List<ReadOnlyMemory<uint>>(4);
        var parts = new List<MeshPart>(4);
        uint[]? filteredPart = null;
        int count = 0;
        foreach (var part in full.Parts)
        {
            bool isHead = part.Node == "head_lod0_mesh";
            bool isBody = part.Node == "body_lod0_mesh";
            bool facialDetail = face is null && part.Node is "eyeLeft_lod0_mesh" or "eyeRight_lod0_mesh" or "teeth_lod0_mesh";
            if (!isHead && !isBody && !facialDetail)
                continue;
            var visibility = isHead ? face : body;
            if (!facialDetail && visibility is { Length: 0 })
                continue;
            ReadOnlyMemory<uint> slice = full.Indices.AsMemory(part.FirstIndex, part.IndexCount);
            uint[]? subset = null;
            if (!facialDetail && visibility is not null)
            {
                var tool = isBody ? editor.Body!.Tool : editor.Face.Tool;
                uint start = isBody ? (uint)editor.Face.Tool.SculptPreviewVertexCount : 0;
                subset = tool.FilterPreviewTriangles(slice, start, visibility);
                slice = subset;
            }
            if (slice.IsEmpty) continue;
            slices.Add(slice);
            parts.Add(part with { FirstIndex = count, IndexCount = slice.Length });
            count += slice.Length;
            filteredPart = subset;
        }
        uint[] indices;
        if (slices.Count == 1 && filteredPart is not null)
            indices = filteredPart;
        else
        {
            indices = new uint[count];
            for (int i = 0; i < slices.Count; i++)
                slices[i].Span.CopyTo(indices.AsSpan(parts[i].FirstIndex));
        }
        return new(full.Indices, full.Parts, face, body, indices, [.. parts]);
    }
}
