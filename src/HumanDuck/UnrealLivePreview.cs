using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record LiveSculptDisplay(string Mode, bool Hair, bool Brows);

internal sealed record UnrealLiveFrame(long Sequence, int ProcessId, int Width, int Height, double? SecondsSinceRequest,
    Camera? RequestedCamera, UnrealLiveStatus Renderer, long EditRevision = 0, long ShapeRevision = 0, string? EditError = null,
    ViewportLight? RequestedLighting = null, string? StageError = null, bool AssemblyCacheHit = false,
    Guid? LibraryCharacterId = null, Guid? LibraryRevision = null, long CharacterSequence = 0);

internal sealed record UnrealLiveStatus(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("pid")] int ProcessId,
    [property: JsonPropertyName("renderer")] string? Renderer,
    [property: JsonPropertyName("rhi")] string? Rhi,
    [property: JsonPropertyName("renderer_settings")] JsonElement? RendererSettings,
    [property: JsonPropertyName("error")] string? Error);

internal sealed partial class UnrealLivePreview(Camera initialCamera, ViewportLight lighting, Size size)
{
    private const int MaximumSide = 960;
    private const uint FrameMagic = 0x464C4448; // HDLF
    private const int HeaderBytes = 32;
    private const string FrameName = "live-frame.bin";
    private const string CommandName = "live-command.json";
    private const string StatusName = "live-status.json";
    private const string StopName = "live-stop";

    // Written and read on the WinForms thread. The file read itself runs on a worker.
    internal LiveSculptDisplay? SculptDisplay { get; set; }
    internal Func<bool>? IsSculptStrokeActive { get; init; }
    internal Camera Camera { get; set; } = initialCamera;
    internal bool RefreshRequested { get; set; }
    internal long? RefreshSequence { get; set; }
    internal ViewportLight Lighting { get; set; } = lighting;

    internal async Task RunAsync(DirectoryInfo host, string editor, UnrealLivePreviewSnapshot snapshot,
        string name, bool nativeFacialGrooms, LumenLibraryRole? libraryRole, Scene? savedNeutral, Func<string> createScratch,
        IProgress<ImportProgress> progress, Func<LiveCharacterInput?> readEdit, Func<bool> canPresentFirst,
        Func<bool> canPreload, Func<LumenLibraryRole, CancellationToken, bool> belongsToLibrary,
        Action<Bitmap, UnrealLiveFrame> present, CancellationToken token, string? materialProject = null)
    {
        var firstCamera = Camera;
        var firstLighting = Lighting;
        string package = Path.Combine(host.FullName, "Character.hdue");
        using var snapshotLifetime = snapshot;
        lifetime = token;
        liveEditor = editor;
        string engineBuild = liveBuild = UnrealLumenPreview.VerifyPreviewEditor(editor);
        var scene = UnrealLumenScene.Create(firstCamera, firstLighting, size, maximumOutputSide: MaximumSide) with
        {
            LiveAppearance = snapshot.LiveAppearance
        };
        await using var roleCache = libraryRole is { } role ? await Task.Run(() =>
            UnrealLumenAssemblyCache.TryAcquireRole(role, editor, engineBuild, existingOnly: false, token), token) : null;
        bool roleCacheHit = roleCache?.TryGetAssembly(out _, out _) == true;
        string assemblyName = roleCache?.AssemblyName ?? name;
        var neutral = await Task.Run(() => snapshot.Prepare(roleCacheHit ? null : package, assemblyName, nativeFacialGrooms,
            savedNeutral, createScratch, progress, token), token);
        snapshot.Dispose();
        var liveCharacter = new UnrealLiveCharacter(neutral, nativeFacialGrooms, inheritUiAndSource: snapshot.InheritUiAndSource);
        progress.Report(new(25, "正在检查 UE 人物装配缓存"));
        await using var packageCache = libraryRole is null ? await Task.Run(() =>
            UnrealLumenAssemblyCache.TryAcquire(package, editor, engineBuild, token), token) : null;
        var cache = roleCache ?? packageCache;
        bool cacheHit = cache?.TryGetAssembly(out _, out _) == true;
        var (target, request, output) = await UnrealLumenPreview.AssemblePackagedHostAsync(host, editor, scene,
            package, progress, live: true, token, cache, materialProject);
        if (libraryRole is { } initial && roleCache is not null && roleCache.TryGetAssembly(out var project, out var blueprint))
            initialRoleAsset = new(initial, roleCache, project, blueprint);
        progress.Report(new(60, "正在启动本机 UE 实时视口"));
        using var engineCancellation = new CancellationTokenSource();
        Task engine = UnrealCharacterTransfer.RenderLiveLumenAsync(target, request, output, engineCancellation.Token);
        // Keep the same camera and logical input surface. Only the offscreen framebuffer is smaller.
        var sculptSize = new UnrealLumenScene.OutputSize(Math.Max(16, (scene.Resolution.Width * 3 + 2) / 4),
            Math.Max(16, (scene.Resolution.Height * 3 + 2) / 4));
        var sentCamera = firstCamera;
        var sentLighting = firstLighting;
        var stage = scene;
        long sent = 0, displayed = -1;
        long sentEdit = 0, displayedEdit = 0;
        long appliedEdit = 0, appliedShape = 0;
        long cameraChangedAt = 0;
        LiveSculptDisplay? sentSculptDisplay = null;
        bool refine = false;
        var requests = new Dictionary<long, (long Sent, Camera Camera, long Edit, long Shape, ViewportLight Lighting, UnrealLumenScene.OutputSize Resolution)>
            { [0] = (Stopwatch.GetTimestamp(), firstCamera, 0, 0, firstLighting, scene.Resolution) };
        UnrealLiveStatus? renderer = null;
        bool presented = false;
        (Bitmap Image, UnrealLiveFrame Frame)? startupFrame = null;
        long activeRoleRevision = 0, firstPresentedAt = 0, hotSentAt = 0;
        LumenLibraryRole? activeRole = libraryRole;
        HotRequest? hotInFlight = null;
        Task<UnrealLiveRoleAsset?>? alternate = null;
        bool preloadScheduled = false, preloadConsumed = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (engine.IsCompleted)
                {
                    await engine;
                    throw new IOException("本机 UE 实时视口已退出。");
                }
                if (renderer is null)
                {
                    var state = ReadStatus(output);
                    if (state is { State: "error", Error: { Length: > 0 } message })
                        throw new IOException(message);
                    if (state is { State: "ready" })
                    {
                        VerifyRenderer(state);
                        renderer = state;
                    }
                }
                else
                {
                    var camera = Camera;
                    var light = Lighting;
                    bool changed = camera != sentCamera;
                    bool lightingChanged = light != sentLighting;
                    if (hotInFlight is { } waiting && Stopwatch.GetElapsedTime(hotSentAt) > TimeSpan.FromSeconds(60))
                    {
                        if (waiting.IsSwitch || queuedRole is not null)
                            throw new UnrealLiveRoleSwitchException("本机 UE 未及时完成换人。");
                        hotInFlight = null;
                        ReportPreloading?.Invoke(false);
                    }
                    if (!preloadScheduled && readyForLibrary && activeRole is { } currentRole && canPreload() &&
                        Stopwatch.GetElapsedTime(firstPresentedAt) >= TimeSpan.FromMilliseconds(700))
                    {
                        preloadScheduled = true;
                        alternate = FindAlternateAsync(currentRole, belongsToLibrary);
                    }
                    HotRequest? outgoing = hotInFlight is null ? queuedRole : null;
                    if (outgoing is null && hotInFlight is null && !preloadConsumed && alternate is { IsCompleted: true } &&
                        displayed == sent && canPreload() && Stopwatch.GetElapsedTime(cameraChangedAt) >= TimeSpan.FromMilliseconds(600))
                    {
                        if (await alternate is { } alternateAsset && alternateAsset.Role != activeRole &&
                            PreloadedCharacterId != alternateAsset.Role.Id)
                            outgoing = new(++nextHotRevision, alternateAsset, null);
                        else
                            preloadConsumed = true;
                    }
                    if (displayed >= 0 && hotInFlight is null && outgoing?.IsSwitch != true && liveCharacter.Revision - displayedEdit < 2 &&
                        readEdit() is { } input && liveCharacter.NeedsUpdate(input))
                        await Task.Run(() => liveCharacter.Publish(output, input, token), token);
                    bool editChanged = liveCharacter.Revision != sentEdit;
                    var sculpt = SculptDisplay;
                    bool displayChanged = sculpt != sentSculptDisplay;
                    if (displayed >= 0 && hotInFlight is null && (RefreshRequested || outgoing is not null || changed || lightingChanged || displayChanged || editChanged || refine && displayed == sent &&
                        Stopwatch.GetElapsedTime(cameraChangedAt) >= TimeSpan.FromMilliseconds(260)))
                    {
                        var nextStage = lightingChanged
                            ? UnrealLumenScene.Create(firstCamera, light, size, maximumOutputSide: MaximumSide) : stage;
                        var settings = UnrealLumenScene.Create(camera, light, size, maximumOutputSide: MaximumSide).Camera;
                        long edit = outgoing?.IsSwitch == true ? 0 : liveCharacter.Revision;
                        if (TrySendCamera(output, sent + 1, settings, edit, nextStage, outgoing, sculpt, sculptSize))
                        {
                            if (RefreshRequested)
                            {
                                RefreshSequence = sent + 1;
                                RefreshRequested = false;
                            }
                            sentSculptDisplay = sculpt;
                            sentCamera = camera;
                            sentLighting = light;
                            stage = nextStage;
                            sentEdit = edit;
                            long timestamp = Stopwatch.GetTimestamp();
                            requests[++sent] = (timestamp, camera, sentEdit, outgoing?.IsSwitch == true ? 0 : liveCharacter.ShapeRevision, light,
                                sculpt is null ? scene.Resolution : sculptSize);
                            if (outgoing is not null)
                            {
                                hotInFlight = outgoing;
                                hotSentAt = timestamp;
                                if (outgoing.IsSwitch)
                                    queuedRole = null;
                                else
                                {
                                    preloadConsumed = true;
                                    ReportPreloading?.Invoke(true);
                                }
                            }
                            refine = sculpt is null && (changed || lightingChanged || displayChanged || editChanged || outgoing?.IsSwitch == true);
                            if (refine)
                                cameraChangedAt = timestamp;
                            // A large burst of pointer events can supersede intermediate frames.
                            requests.Remove(sent - 120);
                        }
                    }
                    long after = displayed;
                    var frame = await Task.Run(() => TryReadFrame(output, after,
                        sequence => requests.TryGetValue(sequence, out var request) ? request.Resolution : null, token), token);
                    if (frame is { } ready)
                    {
                        if (token.IsCancellationRequested || ready.Sequence > sent)
                        {
                            ready.Bitmap.Dispose();
                            token.ThrowIfCancellationRequested();
                            throw new InvalidDataException("UE 返回了尚未发送的相机序号。");
                        }
                        if (hotInFlight is { } command && ready.Sequence == sent)
                        {
                            if (ReadHotAcknowledgement(output, command, ready.Sequence, renderer.ProcessId) is not { } ack)
                            {
                                ready.Bitmap.Dispose();
                                await Task.Delay(32, token);
                                continue;
                            }
                            hotInFlight = null;
                            if (command.Selection is { } selected)
                            {
                                if (!ack.Success)
                                {
                                    ready.Bitmap.Dispose();
                                    throw new UnrealLiveRoleSwitchException(ack.Error ?? "本机 UE 无法加载已装配人物。");
                                }
                                if (activeRole?.Id != selected.Asset.Role.Id)
                                    PreloadedCharacterId = activeRole?.Id;
                                activeRole = selected.Asset.Role;
                                activeRoleRevision = command.Revision;
                                long lastEdit = liveCharacter.LastIssuedRevision;
                                liveCharacter.Retire();
                                liveCharacter = new(selected.Neutral, nativeFacialGrooms, lastEdit);
                                sentEdit = displayedEdit = appliedEdit = appliedShape = 0;
                                startupFrame?.Image.Dispose();
                                startupFrame = null;
                            }
                            else
                            {
                                if (ack.Success)
                                    PreloadedCharacterId = command.Asset.Role.Id;
                                ReportPreloading?.Invoke(false);
                            }
                        }
                        displayed = ready.Sequence;
                        bool found = requests.TryGetValue(displayed, out var sentRequest);
                        double? seconds = found ? Stopwatch.GetElapsedTime(sentRequest.Sent).TotalSeconds : null;
                        string? editError = found && sentRequest.Edit > appliedEdit
                            ? ReadRequestError(output, $"live-edit-error-{sentRequest.Edit}.json", "edit_revision", sentRequest.Edit) : null;
                        string? stageError = ReadRequestError(output, $"live-stage-error-{displayed}.json", "sequence", displayed);
                        if (found && sentRequest.Edit > displayedEdit)
                        {
                            displayedEdit = sentRequest.Edit;
                            liveCharacter.Acknowledge(sentRequest.Edit, sentRequest.Shape);
                        }
                        if (found && editError is null)
                            (appliedEdit, appliedShape) = (sentRequest.Edit, sentRequest.Shape);
                        var result = new UnrealLiveFrame(displayed, renderer.ProcessId, ready.Bitmap.Width,
                            ready.Bitmap.Height, seconds, found ? sentRequest.Camera : null, renderer,
                            appliedEdit, appliedShape, editError, found ? sentRequest.Lighting : null, stageError,
                            cacheHit || activeRoleRevision > 0, activeRole?.Id, activeRole?.Revision, activeRoleRevision);
                        if (desiredRoleRevision != activeRoleRevision)
                            ready.Bitmap.Dispose();
                        else if (presented && visibleRoleRevision == activeRoleRevision)
                            present(ready.Bitmap, result);
                        else
                        {
                            startupFrame?.Image.Dispose();
                            startupFrame = (ready.Bitmap, result);
                        }
                    }
                    // Keep the editable native view until Unreal has applied what the user currently sees.
                    if (startupFrame is { } first && first.Frame.CharacterSequence == desiredRoleRevision && canPresentFirst() && first.Frame.RequestedCamera == Camera &&
                        (first.Frame.RequestedLighting == Lighting || first.Frame.StageError is not null) &&
                        (first.Frame.EditRevision == liveCharacter.Revision || first.Frame.EditError is not null) &&
                        (readEdit() is not { } currentEdit || !liveCharacter.NeedsUpdate(currentEdit)))
                    {
                        startupFrame = null;
                        if (!presented)
                            firstPresentedAt = Stopwatch.GetTimestamp();
                        presented = true;
                        visibleRoleRevision = activeRoleRevision;
                        readyForLibrary = initialRoleAsset is not null;
                        present(first.Image, first.Frame);
                    }
                }
                await Task.Delay(SculptDisplay is not null && (displayed < sent || IsSculptStrokeActive?.Invoke() == true) ? 10 : 32, token);
            }
        }
        catch (IOException error) when (error is not UnrealLiveRoleSwitchException && !token.IsCancellationRequested)
        {
            if (!presented && cacheHit)
                cache?.Invalidate();
            string? details = ReadStatus(output)?.Error ??
                UnrealIdentityImport.LastLogError(Path.Combine(output, "Unreal-Lumen.log"));
            if (string.IsNullOrWhiteSpace(details) || error.Message.Contains(details, StringComparison.Ordinal))
                throw;
            throw new IOException(error.Message + "\n" + details, error);
        }
        finally
        {
            readyForLibrary = false;
            startupFrame?.Image.Dispose();
            if (!engine.IsCompleted)
            {
                try { File.WriteAllBytes(Path.Combine(output, StopName), []); }
                catch (IOException) { engineCancellation.Cancel(); }
                if (await Task.WhenAny(engine, Task.Delay(TimeSpan.FromSeconds(25))) != engine)
                    engineCancellation.Cancel();
            }
            try { await engine; }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
            await ReleaseAdditionalRolesAsync(alternate);
        }
    }

    private static string? ReadRequestError(string output, string name, string key, long expected)
    {
        try
        {
            string path = Path.Combine(output, name);
            if (!File.Exists(path))
                return null;
            using var stream = OpenLiveFile(path);
            if (stream.Length is <= 0 or > 64 * 1024)
                return null;
            using var json = JsonDocument.Parse(stream);
            var value = json.RootElement;
            return value.TryGetProperty(key, out var request) && request.TryGetInt64(out long rejected) &&
                rejected == expected && value.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch (Exception error) when (error is IOException or JsonException) { return null; }
    }

    private static UnrealLiveStatus? ReadStatus(string output)
    {
        try
        {
            using var stream = OpenLiveFile(Path.Combine(output, StatusName));
            return stream.Length is > 0 and <= 64 * 1024
                ? JsonSerializer.Deserialize<UnrealLiveStatus>(stream) : null;
        }
        catch (Exception error) when (error is IOException or JsonException) { return null; }
    }

    private static void VerifyRenderer(UnrealLiveStatus status)
    {
        if (status is not { SchemaVersion: 1, ProcessId: > 0, Rhi: "D3D12 SM6", Renderer: "lumen-hardware-raytracing" } ||
            status.RendererSettings is not { ValueKind: JsonValueKind.Object } settings ||
            !new[] { "r.DynamicGlobalIlluminationMethod", "r.ReflectionMethod", "r.RayTracing.Enable", "r.Lumen.HardwareRayTracing" }
                .All(key => settings.TryGetProperty(key, out var value) && value.TryGetInt32(out int enabled) && enabled == 1))
            throw new InvalidDataException("本机 UE 未确认硬件 Lumen 实时渲染。");
    }

    private static bool TrySendCamera(string output, long sequence, UnrealLumenScene.CameraSettings camera, long editRevision,
        UnrealLumenScene stage, HotRequest? hot, LiveSculptDisplay? sculpt, UnrealLumenScene.OutputSize sculptSize)
    {
        string path = Path.Combine(output, CommandName);
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schema_version = 1, sequence, camera, edit_revision = editRevision,
                sculpt_display = sculpt is null ? null : new { mode = sculpt.Mode, hair = sculpt.Hair, brows = sculpt.Brows, resolution = sculptSize },
                stage = new { lighting = stage.Lighting, exposure_ev = stage.ExposureEv,
                    background_srgb = stage.BackgroundSrgb, floor_srgb = stage.FloorSrgb },
                character = hot?.IsSwitch == true ? hot.Payload : null,
                preload_character = hot?.IsSwitch == false ? hot.Payload : null
            }));
        }
        catch (IOException) { return false; }
        try
        {
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        // Windows can report access denied when the receiver is reading the existing command.
        catch (UnauthorizedAccessException) when (File.Exists(path)) { return false; }
        catch (IOException) { return false; }
    }

    private static FileStream OpenLiveFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static unsafe (long Sequence, Bitmap Bitmap)? TryReadFrame(string output, long displayed,
        Func<long, UnrealLumenScene.OutputSize?> requestedSize, CancellationToken token)
    {
        try
        {
            using var stream = OpenLiveFile(Path.Combine(output, FrameName));
            Span<byte> header = stackalloc byte[HeaderBytes];
            stream.ReadExactly(header);
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
            int width = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
            int height = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
            int stride = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
            if (sequence <= displayed || requestedSize(sequence) is not { } expected)
                return null;
            if (magic != FrameMagic || version != 1 || sequence < 0 || (flags & ~1u) != 0 ||
                width != expected.Width || height != expected.Height || stride != width * 4 ||
                stream.Length != HeaderBytes + stride * height)
                throw new InvalidDataException("UE 实时画面格式与请求不一致。");
            token.ThrowIfCancellationRequested();
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                var bits = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, bitmap.PixelFormat);
                try
                {
                    for (int y = 0; y < height; y++)
                        stream.ReadExactly(new Span<byte>((byte*)bits.Scan0 + y * bits.Stride, stride));
                }
                finally { bitmap.UnlockBits(bits); }
                if ((flags & 1) != 0)
                    bitmap.RotateFlip(RotateFlipType.RotateNoneFlipX);
                return (sequence, bitmap);
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        catch (IOException) { return null; }
    }
}
