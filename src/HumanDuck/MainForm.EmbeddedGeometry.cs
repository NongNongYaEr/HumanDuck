namespace HumanDuck;

internal sealed partial class MainForm
{
    private Scene? embeddedGeometryBaseline;
    private UnrealLiveCharacter? embeddedGeometryWriter;
    private Scene? embeddedShapeScene;
    private bool embeddedShapeBaked;
    private bool embeddedShapeIncludesGarments = true;
    private (Scene Scene, bool Baked, BodyEditor? GestureEditor, long GestureSequence, BodyReleasePreview? CheckedPreview,
        SculptSession? Sculpt, int SculptStrokeId, bool IncludeGarments,
        Task<PreparedGeometry> Task)? embeddedGeometryPreparation;
    private Task? embeddedGarmentPreparation;
    private string? embeddedGeometryPose;
    private Scene? embeddedGeometryPoseScene;
    private UnrealLiveCharacter.ShapeCounts EmbeddedShapeCounts { get; set; }
    private string? embeddedShapeError;
    private readonly Dictionary<Guid, Guid> embeddedGeometrySaves = [];

    private sealed record PreparedGeometry(UnrealLiveCharacter.PreparedEmbeddedShape? Shape, string? Pose) : IDisposable
    {
        public void Dispose() => Shape?.Dispose();
    }

    private int EmbeddedGeometryPreviewLod => EmbeddedShapeCounts.Deformed ? 0 : RequestedViewportLod;
    private bool EmbeddedGeometryUsesStagedBase => fusionEditor is null || fusionEditor.KeepLiveBaseAtZero && EmbeddedCharacterMatches;

    private bool EmbeddedSupportsGeometry => EmbeddedGeometryUsesStagedBase && embeddedLibrary?.ApplyShape is not null &&
        embeddedGeometryWriter is { } writer && EmbeddedGeometryInput is { } visible &&
        embeddedShapeError is null && (ReferenceEquals(embeddedShapeScene, visible) || writer.SupportsEmbeddedShape(visible));

    private void InitializeEmbeddedGeometryBaseline(Scene baseline)
    {
        if (embeddedGeometryBaseline is not null)
            return;
        embeddedGeometryBaseline = baseline;
        embeddedGeometryWriter = new(baseline, useNativeFacialGrooms);
        PrewarmEmbeddedBodyGeometry();
    }

    private LumenLibraryRole? EmbeddedGeometryRole(Scene candidate) =>
        EmbeddedCharacterMatches && embeddedLibrary?.ApplyShape is not null &&
        embeddedGeometryWriter?.SupportsEmbeddedShape(candidate) == true ? libraryLumenSource?.Role : null;

    private void RetainEmbeddedGeometryRole(LumenLibraryRole? role, DnaDocument head, WholeCharacter character)
    {
        if (role is null)
            return;
        libraryLumenSource = (head, character, role, null);
        embeddedWardrobeDetached = true;
    }

    private void PrewarmEmbeddedBodyGeometry()
    {
        if (embeddedGeometryWriter is { } writer &&
            embeddedGeometryPreparation is null && embeddedGarmentPreparation is null)
            embeddedGarmentPreparation = Task.Run(() =>
            {
                try { writer.PrepareEmbeddedGarmentAnchors(); }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException)
                {
                    System.Diagnostics.Trace.WriteLine(error);
                }
            });
    }

    private bool SyncEmbeddedGeometry(EmbeddedLibrary engine)
    {
        if (!EmbeddedGeometryUsesStagedBase || engine.ApplyShape is null || embeddedGeometryBaseline is not { } baseline ||
            embeddedGeometryWriter is not { } writer)
            return false;
        if (uploading || (busy && !SculptReviewActive) || EmbeddedGeometryInput is not { } visible)
            return true;
        if (embeddedGarmentPreparation is { IsCompleted: false })
            return true;
        if (!ReferenceEquals(embeddedShapeScene, visible) && !writer.SupportsEmbeddedShape(visible))
            return false;

        // Direct operations and unbound fusion have already evaluated their final positions.
        // Bound DNA scenes supply rest shape separately and keep Unreal's skeletal pose active.
        bool baked = visible.FaceRig is null || visible.BodyRig is null || visible.IsUnboundFusionPreview;
        bool includeGarments = sculptSession is null || EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Clothing);
        bool shapeChanged = !ReferenceEquals(embeddedShapeScene, visible) || baked != embeddedShapeBaked ||
            includeGarments != embeddedShapeIncludesGarments;
        if (!shapeChanged && embeddedShapeError is not null && embeddedGeometryPreparation is null)
            return true;
        bool needsSync = shapeChanged || !ReferenceEquals(embeddedPoseScene, visible);
        if (!needsSync && embeddedGeometryPreparation is null)
            return true;
        bool waitingForCurrentShape = bodyEditor is { InteractiveSceneIsDrag: true } editorWaiting &&
            ReferenceEquals(editorWaiting.InteractiveScene, visible) &&
            (!editorWaiting.ExactGestureStart.HasValue || editorWaiting.InteractiveSceneSequence != editorWaiting.GestureSequence);

        string? path = engine.ApplyShapeBytes is null ? Path.ChangeExtension(embeddedLog!, ".shape") : null;
        var counts = EmbeddedShapeCounts;
        bool poseMatches = sculptSession is not null && embeddedPoseScene is { } posed &&
            ReferenceEquals(posed.FaceRig, visible.FaceRig) && ReferenceEquals(posed.BodyRig, visible.BodyRig) &&
            ReferenceEquals(posed.AnimatedFaceMaps, visible.AnimatedFaceMaps) && baked == embeddedShapeBaked;
        bool sendPose = !poseMatches && (embeddedPoseScene is not null || !ReferenceEquals(visible, baseline));

        if (embeddedGeometryPreparation is { } pending)
        {
            if (!pending.Task.IsCompleted)
                return true;
            embeddedGeometryPreparation = null;
            try
            {
                using var prepared = pending.Task.GetAwaiter().GetResult();
                bool current = !waitingForCurrentShape &&
                    ReferenceEquals(pending.Scene, visible) && pending.Baked == baked && pending.IncludeGarments == includeGarments;
                bool sameGesture = pending.GestureEditor is { } editor && ReferenceEquals(bodyEditor, editor) &&
                    editor.ExactGestureStart.HasValue && editor.GestureSequence == pending.GestureSequence &&
                    !editor.Compare && editor.InteractiveScene is not null;
                // A held gesture can keep publishing while UE is preparing a frame. Show that frame once,
                // then take the newest scene on the next tick. Release and cancel still require the current scene.
                bool sameSculptStroke = SculptStrokeActive && sculptSession is { } sculpt &&
                    ReferenceEquals(pending.Sculpt, sculpt) && pending.SculptStrokeId == sculpt.StrokeId;
                if (current || sameGesture || sameSculptStroke && pending.IncludeGarments == includeGarments)
                {
                    Present(prepared, pending.Scene, pending.Baked, pending.IncludeGarments);
                    if (sameGesture && pending.CheckedPreview is { } checkedPreview && pending.GestureEditor is { } checkedEditor)
                    {
                        checkedEditor.GesturePresentedPreview = checkedPreview;
                        checkedEditor.VisibleMeasurement = checkedPreview.Exact;
                        checkedEditor.VisibleGuides = BuildBodyMeasurementGuides(checkedPreview.Exact);
                        DisplayBodyEditor(checkedEditor);
                    }
                    return true;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (ReferenceEquals(pending.Scene, visible))
                {
                    Fail(error);
                    return true;
                }
            }
        }
        if (!needsSync || waitingForCurrentShape)
            return true;

        // The render library stays on the WinForms/UE game thread. Build and serialize the expensive
        // geometry, wardrobe anchors and pose separately, with at most one body preparation in flight.
        if (bodyEditor is not null || sculptSession is not null)
        {
            var gesture = bodyEditor is { InteractiveSceneIsDrag: true, ExactGestureStart: not null } active &&
                ReferenceEquals(active.InteractiveScene, visible) ? active : null;
            var checkedPreview = gesture?.GestureCheckedPreview;
            embeddedGeometryPreparation = (visible, baked, gesture, gesture?.GestureSequence ?? 0,
                ReferenceEquals(checkedPreview?.Neutral, visible) ? checkedPreview : null, sculptSession,
                sculptSession?.StrokeId ?? 0, includeGarments, Task.Run(Prepare));
            return true;
        }

        try
        {
            using var prepared = Prepare();
            Present(prepared, visible, baked, includeGarments);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Fail(error);
        }
        return true;

        PreparedGeometry Prepare()
        {
            var pose = sendPose ? UnrealLiveCharacter.DescribeEmbeddedPose(visible, baseline, baked) : null;
            return new(writer.PrepareEmbeddedShape(path, visible, baked, counts, includeGarments), pose);
        }

        void Present(PreparedGeometry prepared, Scene presented, bool isBaked, bool includesGarments)
        {
            if (prepared.Shape is { } shape)
            {
                bool hadShape = EmbeddedShapeCounts.Deformed;
                EmbeddedShapeCounts = writer.ApplyEmbeddedShape(shape, engine);
                if (hadShape != EmbeddedShapeCounts.Deformed)
                    UpdateViewportLodControls();
            }
            bool directPreview = bodyEditor is not null || sculptSession is not null;
            if (prepared.Pose is { } pose && (!directPreview ||
                !ReferenceEquals(embeddedGeometryPoseScene, embeddedPoseScene) || embeddedGeometryPose != pose))
                EmbeddedLibrary.Check(engine.ApplyPose!(pose, pose.Length), "HumanDuckEmbedded_ApplyPose");
            embeddedGeometryPose = directPreview ? prepared.Pose ?? embeddedGeometryPose : null;
            embeddedGeometryPoseScene = embeddedPoseScene = embeddedShapeScene = presented;
            embeddedShapeBaked = isBaked;
            embeddedShapeIncludesGarments = includesGarments;
            embeddedShapeError = null;
            embeddedToolsDirty = true;
        }

        void Fail(Exception error)
        {
            embeddedShapeScene = visible;
            embeddedShapeBaked = baked;
            embeddedShapeIncludesGarments = includeGarments;
            embeddedShapeError = error.Message;
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private void AbandonEmbeddedGeometryPreparation()
    {
        if (embeddedGeometryPreparation is not { } pending)
            return;
        embeddedGeometryPreparation = null;
        _ = pending.Task.ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully)
                task.Result.Dispose();
            else if (task.Exception is { } error)
                System.Diagnostics.Trace.WriteLine(error);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
