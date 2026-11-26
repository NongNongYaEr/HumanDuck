using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private Panel CharacterToolInputSurface => embeddedShown ? embeddedViewport : viewport;
    private EmbeddedLibrary.ToolLine[] embeddedGuideLines = [];
    private EmbeddedLibrary.ToolMarker[] embeddedEditMarkers = [];
    private bool embeddedToolsDirty = true;

    private unsafe void SyncEmbeddedToolOverlay(EmbeddedLibrary engine)
    {
        if (!embeddedToolsDirty || engine.SetToolOverlay is not { } update || worker is not { } view)
            return;
        embeddedToolsDirty = false;
        var size = ViewSize;
        var markers = sculptSession is not null ? SculptMaskMarkers(camera, size) : headEditor is { } head && CanManipulateHeadPreview(head)
            ? HeadEditMarkers(head, view.VisibleScene)
            : fusionEditor is { } fusion ? FusionMarkers(fusion, view.VisibleScene, camera, size) : null;
        var projected = markers?.Select(marker => new EmbeddedLibrary.ToolMarker(
            (float)marker.X / size.Width, (float)marker.Y / size.Height, marker.Style)).ToArray() ?? [];
        var lines = new List<EmbeddedLibrary.ToolLine>();
        if (viewportLayout.ShowPoints && fusionDrag is { } drag)
        {
            var grip = FusionCircle.Grip(drag.Center, drag.Pointer, drag.Current, drag.Radius);
            if (grip != drag.Center)
                lines.Add(new(drag.Center.X / (float)size.Width, drag.Center.Y / (float)size.Height,
                    grip.X / (float)size.Width, grip.Y / (float)size.Height));
        }
        var matrix = camera.Matrix(size);
        if ((SculptBrushGuides() ?? BodyMeasurementGuides()) is { } guides)
        {
            foreach (var guide in guides)
                AddLine(guide.First, guide.Last);
        }
        if (BoneSettings is { Face: true } or { Body: true })
        {
            var skeleton = new List<ViewportBoneSegment>();
            var visible = view.VisibleScene;
            ViewportBoneGeometry.Append(skeleton, visible.FaceRig, visible.BodyRig, BoneSettings);
            // Preserve measurement lines and sample long facial hierarchies across their full range.
            int stride = Math.Max(1, (skeleton.Count + 1799) / 1800);
            for (int index = 0; index < skeleton.Count; index += stride)
                AddLine(skeleton[index].First.Position, skeleton[index].Last.Position);
        }
        var guideLines = lines.ToArray();
        if (embeddedGuideLines.AsSpan().SequenceEqual(guideLines) && embeddedEditMarkers.AsSpan().SequenceEqual(projected))
            return;
        fixed (EmbeddedLibrary.ToolLine* linePointer = guideLines)
        fixed (EmbeddedLibrary.ToolMarker* markerPointer = projected)
        {
            EmbeddedLibrary.Check(update(linePointer, guideLines.Length, markerPointer, projected.Length),
                "HumanDuckEmbedded_SetToolOverlay");
        }
        embeddedGuideLines = guideLines;
        embeddedEditMarkers = projected;

        void AddLine(Vector3 from, Vector3 to)
        {
            if (Project(from) is { } first && Project(to) is { } last)
                lines.Add(new(first.X, first.Y, last.X, last.Y));
        }

        Vector2? Project(Vector3 position)
        {
            var clip = Vector4.Transform(new Vector4(position, 1), matrix);
            if (!(clip.W > 0 && clip.Z >= 0 && clip.Z <= clip.W))
                return null;
            float x = (clip.X / clip.W + 1) / 2, y = (1 - clip.Y / clip.W) / 2;
            return float.IsFinite(x) && float.IsFinite(y) ? new(Math.Clamp(x, -8, 8), Math.Clamp(y, -8, 8)) : null;
        }
    }
}
