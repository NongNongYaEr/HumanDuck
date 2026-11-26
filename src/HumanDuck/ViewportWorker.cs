namespace HumanDuck;

internal sealed class ViewportWorker
{
    private sealed record Frame(Size Size, Camera Camera, ViewportMarker[]? Markers, ViewportGuideSegment[]? Guides);
    private sealed record Request(Scene Scene, Scene RenderedScene, Frame Frame, TaskCompletionSource Completion);
    private sealed record ImportRequest(ImportComparisonPreview? Preview, TaskCompletionSource Completion);

    private readonly object gate = new();
    private readonly Task thread;
    private Request? pending;
    private Frame? redraw;
    private TaskCompletionSource? refresh;
    private ImportRequest? importRequest;
    private TaskCompletionSource<Bitmap?>? thumbnail;
    private bool stopping;
    private Exception? failure;
    private (ViewportAppearance Appearance, ViewportRenderOptions Rendering, bool AlwaysUseHairCards) display =
        (ViewportAppearance.Skin, ViewportRenderOptions.Compatibility, false);
    private ViewportLight lighting;
    private ViewportWardrobeVisibility wardrobeVisibility = ViewportWardrobeVisibility.All;

    internal Scene VisibleScene { get; private set; } = Scene.Empty;
    internal Scene RenderedScene { get; private set; } = Scene.Empty;
    internal ViewportRenderStatus? RenderStatus { get; private set; }
    internal ViewportPresentedRendering? PresentedRendering { get; private set; }

    internal void SetDisplay(ViewportAppearance appearance, ViewportRenderOptions rendering, bool alwaysUseHairCards = false)
    {
        lock (gate)
        {
            if (stopping || display == (appearance, rendering, alwaysUseHairCards))
                return;
            display = (appearance, rendering, alwaysUseHairCards);
            Monitor.Pulse(gate);
        }
    }

    internal ViewportLight Lighting
    {
        set
        {
            lock (gate)
            {
                if (stopping || lighting == value)
                    return;
                lighting = value;
                Monitor.Pulse(gate);
            }
        }
    }

    internal ViewportWardrobeVisibility WardrobeVisibility
    {
        set
        {
            lock (gate)
            {
                if (stopping || wardrobeVisibility == value)
                    return;
                wardrobeVisibility = value;
                Monitor.Pulse(gate);
            }
        }
    }

    internal ViewportWorker(nint window, Action<string> onFailure, Action? onStatusChanged = null)
    {
        thread = Task.Factory.StartNew(() => Run(window, onFailure, onStatusChanged), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal void Redraw(Size size, Camera camera, ViewportMarker[]? markers = null, ViewportGuideSegment[]? guides = null)
    {
        if (size.Width == 0 || size.Height == 0)
            return;
        lock (gate)
        {
            if (stopping)
                return;
            redraw = new(size, camera, markers, guides);
            Monitor.Pulse(gate);
        }
    }

    internal Task ShowAsync(Scene scene, Size size, Camera camera, ViewportMarker[]? markers = null,
        ViewportGuideSegment[]? guides = null, Scene? displayScene = null)
    {
        lock (gate)
        {
            if (stopping)
                return Task.FromException(failure ?? new InvalidOperationException("DX12 视口已关闭。"));
            if (pending is not null)
                return Task.FromException(new InvalidOperationException("已有待上传的预览场景。"));
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = new(scene, displayScene ?? scene, new(size, camera, markers, guides), completion);
            redraw = null;
            Monitor.Pulse(gate);
            return completion.Task;
        }
    }

    internal Task RefreshAsync()
    {
        lock (gate)
        {
            if (stopping)
                return Task.FromException(failure ?? new InvalidOperationException("DX12 视口已关闭。"));
            refresh ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            Monitor.Pulse(gate);
            return refresh.Task;
        }
    }

    internal Task<Bitmap?> CaptureThumbnailAsync()
    {
        lock (gate)
        {
            if (stopping || thumbnail is not null)
                return Task.FromResult<Bitmap?>(null);
            thumbnail = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Monitor.Pulse(gate);
            return thumbnail.Task;
        }
    }

    internal Task StopAsync()
    {
        lock (gate)
        {
            stopping = true;
            pending?.Completion.TrySetCanceled();
            pending = null;
            refresh?.TrySetCanceled();
            refresh = null;
            importRequest?.Completion.TrySetCanceled();
            importRequest = null;
            thumbnail?.TrySetResult(null);
            thumbnail = null;
            Monitor.Pulse(gate);
        }
        return thread;
    }

    internal Task SetImportComparisonAsync(ImportComparisonPreview? preview)
    {
        lock (gate)
        {
            if (stopping)
                return Task.FromException(failure ?? new InvalidOperationException("DX12 视口已关闭。"));
            importRequest?.Completion.TrySetCanceled();
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            importRequest = new(preview, completion);
            Monitor.Pulse(gate);
            return completion.Task;
        }
    }

    private void Run(nint window, Action<string> onFailure, Action? onStatusChanged)
    {
        Request? active = null;
        TaskCompletionSource? activeRefresh = null;
        ImportRequest? activeImport = null;
        TaskCompletionSource<Bitmap?>? activeThumbnail = null;
        try
        {
            using var viewport = new NativeViewport(window);
            Frame? presented = null;
            var presentedDisplay = display;
            ViewportLight presentedLighting = default;
            ViewportWardrobeVisibility presentedWardrobe = ViewportWardrobeVisibility.All;
            ImportComparisonPreview? presentedImport = null;
            while (true)
            {
                Frame? frame;
                Frame? requestedRedraw;
                (ViewportAppearance Appearance, ViewportRenderOptions Rendering, bool AlwaysUseHairCards) requestedDisplay;
                ViewportLight light;
                ViewportWardrobeVisibility visibility;
                lock (gate)
                {
                    while (!stopping && pending is null && redraw is null && refresh is null && importRequest is null && thumbnail is null &&
                        (presented is null || (presentedDisplay == display && presentedLighting == lighting &&
                            presentedWardrobe == wardrobeVisibility)))
                        Monitor.Wait(gate);
                    if (stopping)
                        return;
                    active = pending;
                    activeRefresh = refresh;
                    activeImport = importRequest;
                    activeThumbnail = thumbnail;
                    requestedRedraw = redraw;
                    frame = active?.Frame ?? requestedRedraw ?? presented;
                    requestedDisplay = display;
                    light = lighting;
                    visibility = wardrobeVisibility;
                    pending = null;
                    refresh = null;
                    importRequest = null;
                    thumbnail = null;
                    if (active is null)
                        redraw = null;
                }

                var sceneToRender = active?.RenderedScene ?? RenderedScene;
                if (activeRefresh is not null && (frame is null || ReferenceEquals(sceneToRender, Scene.Empty)))
                {
                    activeRefresh.TrySetException(new InvalidOperationException("当前没有可刷新的预览。"));
                    activeRefresh = null;
                }
                if (frame is null)
                {
                    if (activeImport?.Preview is not null)
                        activeImport.Completion.TrySetException(new InvalidOperationException("当前没有可叠加的拟合预览。"));
                    else
                        activeImport?.Completion.TrySetResult();
                    activeImport = null;
                    activeThumbnail?.TrySetResult(null);
                    activeThumbnail = null;
                    continue;
                }

                bool uploading = active is not null || activeRefresh is not null ||
                    visibility != presentedWardrobe && (sceneToRender.WardrobeLayers.Length != 0 || sceneToRender.NativeOutfitLayer is not null) ||
                    requestedDisplay.AlwaysUseHairCards != presentedDisplay.AlwaysUseHairCards &&
                    (sceneToRender.CreatorBrowCards is not null ||
                     sceneToRender.Appearance is { LashesEnabled: true, LashStyle: not LashStyle.None });
                if (uploading)
                {
                    try
                    {
                        var render = ViewportWardrobe.Filter(sceneToRender, visibility);
                        viewport.UploadMouthPreview(WardrobeRendering.Apply(render, requestedDisplay.AlwaysUseHairCards), requestedDisplay.AlwaysUseHairCards);
                    }
                    catch (InvalidOperationException error) when (active is not null || activeRefresh is not null)
                    {
                        if (active is null && requestedRedraw is not null)
                        {
                            lock (gate)
                            {
                                if (pending is null)
                                    redraw ??= requestedRedraw;
                            }
                        }
                        active?.Completion.TrySetException(error);
                        activeRefresh?.TrySetException(error);
                        if (activeImport is not null)
                        {
                            lock (gate)
                            {
                                if (importRequest is null)
                                    importRequest = activeImport;
                                else
                                    activeImport.Completion.TrySetCanceled();
                            }
                            activeImport = null;
                        }
                        active = null;
                        activeRefresh = null;
                        activeThumbnail?.TrySetResult(null);
                        activeThumbnail = null;
                        continue;
                    }
                }
                var comparison = activeImport is null ? presentedImport : activeImport.Preview;
                // Read back the already requested output size and keep only a small managed image.
                bool capture = activeThumbnail is not null && !ReferenceEquals(sceneToRender, Scene.Empty) &&
                    (long)frame.Size.Width * frame.Size.Height <= 8_500_000;
                try
                {
                    viewport.SetImportComparisonSource(comparison?.Source);
                    Draw(comparison?.Style);
                    presentedImport = comparison;
                    activeImport?.Completion.TrySetResult();
                }
                catch (Exception error) when (activeImport is not null && error is InvalidOperationException or EntryPointNotFoundException)
                {
                    viewport.SetImportComparisonSource(null);
                    presentedImport = null;
                    Draw(null);
                    activeImport.Completion.TrySetException(error);
                }
                activeImport = null;

                void Draw(ImportComparisonStyle? style)
                {
                    try { Render(capture); }
                    catch (InvalidOperationException) when (capture)
                    {
                        capture = false;
                        Render(false);
                    }

                    void Render(bool withReadback) => viewport.Draw(frame.Size, frame.Camera, capture: withReadback,
                        markers: frame.Markers, appearance: requestedDisplay.Appearance, guides: frame.Guides,
                        lighting: light, rendering: requestedDisplay.Rendering, comparison: style);
                }

                if (activeThumbnail is not null)
                {
                    Bitmap? image = null;
                    try
                    {
                        if (capture)
                            image = viewport.ReadLastFrame(frame.Size, new Size(300, 200));
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException) { }
                    if (!activeThumbnail.TrySetResult(image))
                        image?.Dispose();
                    activeThumbnail = null;
                }
                presented = frame;
                presentedDisplay = requestedDisplay;
                presentedLighting = light;
                presentedWardrobe = visibility;
                if (active is not null)
                {
                    VisibleScene = active.Scene;
                    RenderedScene = active.RenderedScene;
                }
                if ((uploading && viewport.UploadedStatus != RenderStatus) || viewport.PresentedRendering != PresentedRendering)
                {
                    if (uploading)
                        RenderStatus = viewport.UploadedStatus;
                    PresentedRendering = viewport.PresentedRendering;
                    onStatusChanged?.Invoke();
                }
                active?.Completion.TrySetResult();
                activeRefresh?.TrySetResult();
                active = null;
                activeRefresh = null;
            }
        }
        catch (Exception error)
        {
            lock (gate)
            {
                failure = error;
                stopping = true;
                active?.Completion.TrySetException(error);
                pending?.Completion.TrySetException(error);
                pending = null;
                activeRefresh?.TrySetException(error);
                activeImport?.Completion.TrySetException(error);
                importRequest?.Completion.TrySetException(error);
                importRequest = null;
                refresh?.TrySetException(error);
                refresh = null;
                activeThumbnail?.TrySetResult(null);
                thumbnail?.TrySetResult(null);
                thumbnail = null;
            }
            onFailure(error.Message);
        }
    }
}
