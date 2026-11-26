namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed partial class SculptSession
    {
        private EmbeddedLibrary.LocalMeshVertex[] rawVertices = [];
        private uint[]? lastIsolatedIndices;
        private uint[] compactIndices = [], sourceVertices = [];
        private int[] vertexToCompact = [];
        private int compactVertexCount;

        // The native call copies the payload before returning. This buffer is owned by the UI thread.
        internal EmbeddedLibrary.LocalMeshVertex[] PrepareRawUpload(Vertex[] vertices, ref uint[] indices, bool isolated)
        {
            if (isolated && indices != lastIsolatedIndices)
            {
                if (vertexToCompact.Length != vertices.Length)
                {
                    vertexToCompact = new int[vertices.Length];
                    sourceVertices = new uint[vertices.Length];
                }
                else
                    Array.Clear(vertexToCompact);
                if (compactIndices.Length != indices.Length)
                    compactIndices = new uint[indices.Length];
                compactVertexCount = 0;
                for (int i = 0; i < indices.Length; i++)
                {
                    uint original = indices[i];
                    // Zero is unmapped. The other entries hold the compact index plus one.
                    ref int mapped = ref vertexToCompact[original];
                    if (mapped == 0)
                    {
                        sourceVertices[compactVertexCount++] = original;
                        mapped = compactVertexCount;
                    }
                    compactIndices[i] = (uint)(mapped - 1);
                }
                lastIsolatedIndices = indices;
            }
            int count = isolated ? compactVertexCount : vertices.Length;
            if (rawVertices.Length != count)
                rawVertices = new EmbeddedLibrary.LocalMeshVertex[count];
            if (isolated)
            {
                indices = compactIndices;
                for (int i = 0; i < count; i++)
                    rawVertices[i] = MapEmbeddedVertex(vertices[sourceVertices[i]]);
            }
            else
            {
                for (int i = 0; i < count; i++)
                    rawVertices[i] = MapEmbeddedVertex(vertices[i]);
            }
            return rawVertices;
        }
    }

    private (int Mode, ViewportRenderOptions Rendering)? embeddedDisplay;
    private Scene? embeddedRawScene;
    private (bool Texture, bool Refine) embeddedRawTexture;
    private bool embeddedRawVisible;
    private bool embeddedHeadOnly;
    private string? embeddedRawIssue;

    private ViewportLight NormalizeEmbeddedLight(ViewportLight light)
    {
        var preset = light.Preset switch
        {
            ViewportLighting.Studio => ViewportLighting.CreatorStudio,
            ViewportLighting.Soft => ViewportLighting.CreatorPortrait,
            ViewportLighting.Rim => ViewportLighting.CreatorSplit,
            _ => light.Preset
        };
        if (embeddedWorkspace?.CreatorLightingPresets.Contains(preset) != true)
            preset = ViewportLighting.CreatorStudio;
        return new(preset, light.YawDegrees, light.BackgroundRgb);
    }

    private void SyncEmbeddedDisplay(EmbeddedLibrary engine)
    {
        if (engine.SetDisplay is not { } setDisplay)
            return;
        var settings = EffectiveViewportDisplay;
        int mode = SculptQuickClay && engine.SupportsSculptClay && embeddedWorkspace?.SculptClay == true
            ? 4 : (settings.ViewMode, settings.Material) switch
        {
            (ViewportViewMode.Wireframe, _) or (_, ViewportPreviewMaterial.Topology) => 2,
            (ViewportViewMode.Unlit, _) => 3,
            (_, ViewportPreviewMaterial.Clay) => 1,
            _ => 0
        };
        var display = (mode, settings.Rendering);
        if (embeddedDisplay == display)
            return;
        EmbeddedLibrary.Check(setDisplay(mode, (int)display.Rendering.Percent, display.Rendering.DirectShadows ? 1 : 0),
            "HumanDuckEmbedded_SetDisplay");
        embeddedDisplay = display;
    }

    private bool EmbeddedHeadOnlyRequested => restoreReviewScene is null && EmbeddedCharacterMatches && sculptSession is null && !showWholeCharacter && !showOriginalCharacter &&
        (fitComparison is null || reviewViewRequested == LatestFitView) && embeddedLibrary?.SetHeadOnly is not null;

    private bool EmbeddedFusionResult => RequireUnrealViewport && !embeddedFailed && fusionEditor is null &&
        showWholeCharacter && !showOriginalCharacter && wholeCharacter?.Fusion is not null && !EmbeddedCharacterMatches;

    private bool EmbeddedRawSceneRequested
    {
        get
        {
            if (embeddedWorkspace?.SceneOnly == true || restoreReviewScene is not null || EmbeddedFusionResult)
                return true;
            if (sculptSession is { } sculpt)
                return !EmbeddedCharacterMatches || sculpt.Body is null || sculpt.PreviewWithSculptIsolation;
            return showOriginalCharacter || showWholeCharacter && ImportedHeadWithBody && !EmbeddedCharacterMatches ||
                !showWholeCharacter && !EmbeddedHeadOnlyRequested ||
                fitComparison is not null && reviewViewRequested != LatestFitView ||
                fusionEditor is not null && !EmbeddedGeometryUsesStagedBase;
        }
    }

    private bool EmbeddedCanShowRawScene => RequireUnrealViewport && !embeddedFailed && EmbeddedRawSceneRequested &&
        HasViewportScene && EmbeddedGeometryInput is { Vertices.Length: > 0 } &&
        !(EmbeddedFusionResult && embeddedRawIssue is not null && ReferenceEquals(embeddedRawScene, EmbeddedGeometryInput)) &&
        (embeddedLibrary is null || embeddedLibrary is { SetLocalMesh: not null, SetRawMeshVisible: not null });

    private unsafe bool SyncEmbeddedRawScene(EmbeddedLibrary engine)
    {
        bool headOnly = EmbeddedHeadOnlyRequested;
        if (engine.SetHeadOnly is { } setHeadOnly && embeddedHeadOnly != headOnly)
        {
            EmbeddedLibrary.Check(setHeadOnly(headOnly ? 1 : 0), "HumanDuckEmbedded_SetHeadOnly");
            embeddedHeadOnly = headOnly;
            embeddedClothingVisible = null;
        }
        if (engine is not { SetLocalMesh: { } setMesh, SetRawMeshVisible: { } showRaw })
            return false;
        if (!EmbeddedCanShowRawScene)
        {
            if (embeddedRawVisible)
                EmbeddedLibrary.Check(showRaw(0), "HumanDuckEmbedded_SetRawMeshVisible");
            embeddedRawVisible = false;
            if (embeddedRawIssue is not null)
                embeddedRawScene = null;
            embeddedRawIssue = null;
            return false;
        }
        if (uploading || busy && !SculptReviewActive && restoreReviewScene is null)
            return true;
        var visible = EmbeddedGeometryInput!;
        bool isolated = sculptSession?.PreviewWithSculptIsolation == true;
        bool restoredTexture = !isolated && (sculptSession is null || SculptBaseColor || sculptResultPreview) &&
            visible.MaterialMaps is { Enabled: true, Face.BaseColor: not null } &&
            (restoreReviewScene is not null || fitComparison?.FaceTracking?.CreatorCustomHead == true);
        bool refineTexture = restoredTexture && (sculptSession is null || sculptResultPreview);
        if (!ReferenceEquals(embeddedRawScene, visible) || embeddedRawTexture != (restoredTexture, refineTexture))
        {
            embeddedRawScene = visible;
            embeddedRawTexture = (restoredTexture, refineTexture);
            var display = visible;
            if (restoredTexture || sculptSession is null && restoreReviewScene is null && !showOriginalCharacter &&
                (fusionEditor is not null || surfaceEditor is not null || wholeCharacter?.Fusion is not null || mouthEditor is not null))
            {
                display = visible with { Vertices = SurfaceRendering.SkinPreviewVertices(visible) };
                if (restoredTexture || visible.Appearance is { LashStyleOverride: true })
                    display = MouthRendering.Apply(display, visible.Appearance);
            }
            var indices = display.Indices;
            var source = display.Vertices;
            if (refineTexture)
                (source, indices) = HeadTextureTransfer.PreviewMesh(visible, display);
            var vertices = sculptSession is { } editor ? editor.PrepareRawUpload(source, ref indices, isolated) :
                BuildEmbeddedLocalVertices(source);
            int result;
            fixed (EmbeddedLibrary.LocalMeshVertex* vertex = vertices)
            fixed (uint* index = indices)
                result = setMesh(6, vertex, vertices.Length, index, indices.Length);
            embeddedRawIssue = result == 0 ? null : "当前对照网格超出 UE 预览可用范围";
            if (result != 0 && restoreReviewScene is not null)
            {
                restorePreviewFailed?.Invoke(new InvalidOperationException(embeddedRawIssue));
                return true;
            }
            if (result != 0 && EmbeddedFusionResult)
            {
                if (embeddedRawVisible)
                    EmbeddedLibrary.Check(showRaw(0), "HumanDuckEmbedded_SetRawMeshVisible");
                embeddedRawVisible = false;
                RefreshEmbeddedWorkspace();
                RequestAutomaticLumenPreview();
                return true;
            }
        }
        if (!embeddedRawVisible && embeddedRawIssue is null)
        {
            EmbeddedLibrary.Check(showRaw(1), "HumanDuckEmbedded_SetRawMeshVisible");
            embeddedRawVisible = true;
        }
        return true;
    }
}
