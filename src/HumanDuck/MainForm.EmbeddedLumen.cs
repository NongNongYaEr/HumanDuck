using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HumanDuck;

internal sealed record EmbeddedWorkspaceOptions(string Library, string Project, string LogDirectory, string? PackageSha256,
    bool NativeFacialGrooms, AuthoredGroomSlot[] AuthoredGroomSlots, ViewportLighting[] CreatorLightingPresets,
    IReadOnlyDictionary<string, int> ScalpGroomVariants, IReadOnlySet<int> EyelashGroomVariants, bool SculptClay)
{
    internal bool SceneOnly => PackageSha256 is null;

    internal static EmbeddedWorkspaceOptions? Packaged()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "Lumen");
        if (!Directory.Exists(root))
            return null;
        var options = Load(root, Path.Combine(WorkspacePaths.UserData, "PreviewLogs"));
        return options.SceneOnly ? options : throw new InvalidDataException("纯净运行时需要空场景清单。");
    }

    internal static EmbeddedWorkspaceOptions Load(string runtimeDirectory, string logDirectory)
    {
        string root = Path.GetFullPath(runtimeDirectory);
        using var stage = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Stage.json")));
        var metadata = stage.RootElement;
        if (!metadata.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("内嵌 Lumen 运行时清单不完整。");
        bool sceneOnly = metadata.TryGetProperty("sceneOnly", out var mode) && mode.ValueKind == JsonValueKind.True;
        bool hasRole = metadata.TryGetProperty("characterPackageSha256", out var hash);
        string? sha = hasRole && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
        if (sceneOnly ? hasRole : sha is not { Length: 64 } || !sha.All(Uri.IsHexDigit))
            throw new InvalidDataException("内嵌 Lumen 的人物包校验值与运行模式不符。");

        string projectRoot = Path.Combine(root, "Windows", "HumanDuckEmbeddedPreview");
        bool shipping = metadata.TryGetProperty("configuration", out var config) && config.ValueKind == JsonValueKind.String &&
            config.GetString() == "Shipping";
        string library = Path.Combine(projectRoot, "Binaries", "Win64", shipping ?
            "HumanDuckEmbeddedPreviewLibrary-Win64-Shipping.dll" : "HumanDuckEmbeddedPreviewLibrary.dll");
        string project = Path.Combine(projectRoot, "HumanDuckEmbeddedPreview.uproject");
        if (!File.Exists(library) || !File.Exists(project))
            throw new FileNotFoundException("内嵌 UE 的项目或 DLL 缺失。", projectRoot);
        bool nativeFacialGrooms = metadata.TryGetProperty("nativeFacialGrooms", out var native) &&
            native.ValueKind == JsonValueKind.True;
        var authored = new List<AuthoredGroomSlot>();
        if (metadata.TryGetProperty("authoredGroomSlots", out var slots))
        {
            if (slots.ValueKind != JsonValueKind.Array || slots.GetArrayLength() > 6)
                throw new InvalidDataException("内嵌 Lumen 暂存的原生毛发槽无效。");
            foreach (var item in slots.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String ||
                    !Enum.TryParse<AuthoredGroomSlot>(item.GetString(), ignoreCase: true, out var slot) ||
                    !Enum.IsDefined(slot) || authored.Contains(slot))
                    throw new InvalidDataException("内嵌 Lumen 暂存的原生毛发槽无效。");
                authored.Add(slot);
            }
        }
        var lighting = new List<ViewportLighting>();
        if (metadata.TryGetProperty("creatorLightingPresets", out var presets))
        {
            if (presets.ValueKind != JsonValueKind.Array || presets.GetArrayLength() > 8)
                throw new InvalidDataException("内嵌 Lumen 的灯光预设清单无效。");
            foreach (var item in presets.EnumerateArray())
            {
                if (!item.TryGetInt32(out int value) || (ViewportLighting)value is < ViewportLighting.CreatorStudio or > ViewportLighting.CreatorTextureBooth ||
                    lighting.Contains((ViewportLighting)value))
                    throw new InvalidDataException("内嵌 Lumen 的灯光预设清单无效。");
                lighting.Add((ViewportLighting)value);
            }
        }
        var variants = new Dictionary<string, int>(StringComparer.Ordinal);
        if (metadata.TryGetProperty("scalpGroomVariants", out var scalp))
        {
            if (scalp.ValueKind != JsonValueKind.Object || !authored.Contains(AuthoredGroomSlot.Hair))
                throw new InvalidDataException("内嵌 Lumen 暂存的头发款式清单无效。");
            foreach (var item in scalp.EnumerateObject())
            {
                if (item.Name != "long-straight" || !item.Value.TryGetInt32(out int variant) || variant != 1 ||
                    !variants.TryAdd(item.Name, variant))
                    throw new InvalidDataException("内嵌 Lumen 暂存的头发款式清单无效。");
            }
        }
        var eyelashes = new HashSet<int>();
        if (metadata.TryGetProperty("eyelashGroomVariants", out var lashes))
        {
            if (lashes.ValueKind != JsonValueKind.Array || !authored.Contains(AuthoredGroomSlot.Eyelashes))
                throw new InvalidDataException("内嵌 Lumen 的原生睫毛清单无效。");
            foreach (var item in lashes.EnumerateArray())
                if (!item.TryGetInt32(out int value) || value is < 1 or > 6 || !eyelashes.Add(value))
                    throw new InvalidDataException("内嵌 Lumen 的原生睫毛清单无效。");
        }
        bool sculptClay = metadata.TryGetProperty("sculptClay", out var clay) && clay.ValueKind == JsonValueKind.True &&
            File.Exists(Path.Combine(projectRoot, "Content", "HumanDuck", "M_HumanDuck_SculptClay.uasset"));
        return new(library, project, Path.GetFullPath(logDirectory), sha, nativeFacialGrooms, authored.ToArray(),
            lighting.ToArray(), variants, eyelashes, sculptClay);
    }
}

internal sealed partial class MainForm
{
    private readonly EmbeddedSurface embeddedViewport = new()
    {
        Name = "embeddedLumenViewport", AccessibleName = "内嵌 UE Lumen 视口",
        BackColor = StudioStyle.Canvas, Visible = false, TabStop = true, AllowDrop = true
    };
    private EmbeddedWorkspaceOptions? embeddedWorkspace;
    private EmbeddedLibrary? embeddedLibrary;
    private System.Windows.Forms.Timer? embeddedTimer;
    private Scene? embeddedPoseScene;
    private bool? embeddedGroomsVisible;
    private bool? embeddedClothingVisible;
    private AuthoredGroomWardrobe? embeddedRenderedGroomDraft;
    private ViewportLight? embeddedLighting;
    private readonly HashSet<AuthoredGroomSlot> embeddedHiddenGrooms = [];
    private (int Lod, bool Cards)? embeddedGroomLod;
    private (Camera Camera, Size Size, float LightYaw)? embeddedFraming;
    private bool embeddedLaunchQueued, embeddedInitialized, embeddedReady, embeddedShown, embeddedFailed, embeddedTicking;
    private bool transferringEmbeddedToolCapture;
    private readonly Stopwatch embeddedFirstFrameWait = new();
    private bool preparingFirstProjectFrame;
    private string? embeddedLog;
    private bool resumeLumenAfterEmbeddedEdit;

    private bool EmbeddedLumenVisible => embeddedShown && embeddedReady && embeddedViewport.Visible;
    private bool RequireUnrealViewport => embeddedWorkspace is not null;
    private bool CanUseAdvancedViewportCamera => RequireUnrealViewport
        ? embeddedLibrary?.SetCameraProjection is not null
        : liveUnrealOverlay is null && lumenPreviewView is null;

    private void SetUnrealViewportNotice(string message)
    {
        if (RequireUnrealViewport)
            viewportLayout.RequireUnrealViewport(message);
    }

    private void ResumeLumenAfterEmbeddedEdit()
    {
        if (resumeLumenAfterEmbeddedEdit && !busy && !uploading && !closing)
        {
            resumeLumenAfterEmbeddedEdit = false;
            RequestAutomaticLumenPreview();
        }
    }

    internal void EnableEmbeddedWorkspace(EmbeddedWorkspaceOptions options)
    {
        embeddedWorkspace = options;
        useNativeFacialGrooms = options.NativeFacialGrooms;
        AutoLumenPreviewOverride = true;
        viewportAutoUnrealLumen.Available = false;
        UpdateUnrealDisplayModes();
        viewportLayout.MountEmbeddedLumenSurface(embeddedViewport);
        SetUnrealViewportNotice("正在准备 UE Lumen…");
        WireHeadViewportEditing(embeddedViewport);
        WireSculptViewport(embeddedViewport);
        WireFusionViewportEditing(embeddedViewport);
        WireViewportNavigation(embeddedViewport);
        WireModelDrop(embeddedViewport);
        foreach (var slot in options.AuthoredGroomSlots)
        {
            var item = new ToolStripMenuItem(slot.Label()) { Name = $"viewportShowGroom{slot}", Checked = true, Tag = slot };
            item.Click += (_, _) =>
            {
                if (!EmbeddedLumenVisible)
                    return;
                if (!embeddedHiddenGrooms.Add(slot))
                    embeddedHiddenGrooms.Remove(slot);
                item.Checked = !embeddedHiddenGrooms.Contains(slot);
                embeddedGroomsVisible = null;
            };
            viewportAuthoredGrooms.DropDownItems.Add(item);
        }
        StyleMenu(viewportAuthoredGrooms);
        embeddedTimer = new System.Windows.Forms.Timer { Interval = 15 };
        embeddedTimer.Tick += (_, _) => TickEmbeddedWorkspace();
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized) embeddedFirstFrameWait.Stop();
        };
        Disposed += (_, _) => StopEmbeddedWorkspace();
    }

    private bool EmbeddedCharacterMatches => embeddedWorkspace is { } options && !embeddedFailed &&
        libraryLumenSource is { } source && (embeddedWardrobeDetached ||
            currentLibraryCharacter is { } entry && entry.Id == source.Role.Id && entry.Revision == source.Role.Revision) &&
        ReferenceEquals(dna, source.Head) && ReferenceEquals(wholeCharacter, source.Character) &&
        useNativeFacialGrooms == options.NativeFacialGrooms &&
        source.Role.PackageSha256.Equals(options.PackageSha256, StringComparison.OrdinalIgnoreCase);

    private bool EmbeddedUsesNativeGrooms => embeddedWorkspace is { } options &&
        (options.NativeFacialGrooms || options.AuthoredGroomSlots.Length > 0);
    private bool CanSetEmbeddedGroomLod => embeddedWorkspace is { AuthoredGroomSlots.Length: > 0 } &&
        embeddedLibrary?.SetGroomPreviewLod is not null;
    private bool EmbeddedCanSetCreatorLighting => embeddedWorkspace is { CreatorLightingPresets.Length: > 0 } &&
        (!embeddedInitialized || embeddedLibrary?.SetCreatorLighting is not null);

    private bool CanPresentEmbeddedWorkspace => (EmbeddedCharacterMatches || embeddedLibraryTransfer || EmbeddedCanShowRawScene) &&
        !closing && !viewportFailed && !embeddedFailed && worker is not null && faceTrackingCanvas is null &&
        (liveUnrealCancellation is null || (liveLinkedMaterials || liveFusionMaterials) && liveUnrealOverlay is null) && lumenPreviewView is null &&
        ViewSize is { Width: >= 16, Height: >= 16 };

    private string? EmbeddedFallbackReason
    {
        get
        {
            if (embeddedRawIssue is { } rawIssue)
                return rawIssue;
            if (EmbeddedCanShowRawScene)
                return null;
            if (embeddedShapeError is not null)
                return "UE 未能更新当前形变，视口保留上一次形状";
            if (!EmbeddedSupportsGeometry && !EmbeddedOriginalShape)
                return "当前形变正在等待 UE 网格";
            if (!EmbeddedSupportsAppearanceDrafts &&
                (surfaceEditor is { } surface && surface.Displayed != surface.Initial ||
                 mouthEditor is { } mouth && mouth.Rendered != mouth.Original || HasTextureDraft))
                return "当前材质草稿正在等待 UE 资源";
            if (wardrobeEditor is { } wardrobe && !EmbeddedWardrobeCanPresent(wardrobe))
                return "当前穿戴正在等待 UE 资源";
            return null;
        }
    }

    private bool EmbeddedOriginalShape =>
        (fusionEditor is null || fusionEditor.KeepLiveBaseAtZero && fusionEditor.Data.IsUnchangedBase(fusionPanel.Ratios)) &&
        (headEditor is not { } head || embeddedLibrary?.SetToolOverlay is not null &&
            !(headDrag?.Draft is not null || headDrag?.StatisticalPreview is not null || head.PendingStatistics is not null ||
                ((head.ProportionPreview ?? head.State).HasShape &&
                    !GetHeadEditPreviewRequest(head).Before))) &&
        bodyEditor is not { HasShapeChange: true, Compare: false } && sculptSession is not { Dirty: true, Compare: false };

    private bool EmbeddedWardrobeCanPresent(WardrobeEditor editor)
    {
        var rendered = editor.Rendered ?? editor.Original;
        if (rendered == editor.Original)
            return true;
        if (embeddedScalpBaseline is { } staged && TryEmbeddedScalpWardrobe(staged, rendered, out _))
            return true;
        if (EmbeddedLocalWardrobeCanPresent(rendered))
            return true;
        if (!EmbeddedUsesNativeGrooms || (rendered with { AuthoredGrooms = editor.Original.AuthoredGrooms }) != editor.Original ||
            editor.Original.AuthoredGrooms is not { } original || embeddedLibrary?.SetGroomComponentVisibility is null)
            return false;
        return rendered.AuthoredGrooms?.Items().All(item => original[item.Slot] == item.Link) != false;
    }

    private void RefreshEmbeddedWorkspace()
    {
        if (embeddedWorkspace is null || closing || embeddedFailed)
            return;
        if (!CanPresentEmbeddedWorkspace)
        {
            if (embeddedShown)
                SetUnrealViewportNotice("正在准备当前人物的 UE Lumen…");
            ShowEmbeddedSurface(false);
            return;
        }
        if (embeddedInitialized)
        {
            if (!preparingFirstProjectFrame)
                ShowEmbeddedSurface(true);
            return;
        }
        if (embeddedLaunchQueued || embeddedLibrary is not null || !IsHandleCreated)
            return;
        embeddedLaunchQueued = true;
        BeginInvoke(() => StartEmbeddedWorkspace());
    }

    private void StartEmbeddedWorkspace(bool preparingProject = false)
    {
        embeddedLaunchQueued = false;
        bool present = CanPresentEmbeddedWorkspace;
        if (embeddedInitialized || embeddedFailed || !present && !preparingProject ||
            embeddedWorkspace is not { } options || embeddedTimer is not { } timer)
            return;
        try
        {
            Directory.CreateDirectory(options.LogDirectory);
            embeddedLog = Path.Combine(options.LogDirectory,
                $"workspace-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Environment.ProcessId}-UE.log");
            var engine = new EmbeddedLibrary(options.Library);
            if (engine.SetCamera is null || engine.ApplyPose is null)
                throw new InvalidOperationException("内嵌 UE 需要工作区相机和姿态接口。");
            if (options.NativeFacialGrooms && (engine.GetGroomStatus is null || engine.SetGroomVisibility is null))
                throw new InvalidOperationException("内嵌 UE 缺少原生眉毛接口。");
            if (options.AuthoredGroomSlots.Length > 0 && (engine.GetGroomComponentCount is null ||
                engine.GetGroomComponentStatus is null || engine.SetGroomComponentVisibility is null))
                throw new InvalidOperationException("内嵌 UE 缺少原生毛发槽接口。");
            if (options.ScalpGroomVariants.Count > 0 && (engine.SetScalpGroomVariant is null || engine.GetScalpGroomVariant is null))
                throw new InvalidOperationException("内嵌 UE 缺少官方头发切换接口。");
            if (options.EyelashGroomVariants.Count > 0 &&
                (engine.SetEyelashGroomVariant is null || engine.GetEyelashGroomVariant is null || engine.SetEyelashGroomStyle is null))
                throw new InvalidOperationException("内嵌 UE 缺少官方睫毛切换接口。");
            embeddedLibrary = engine;
            status.Text = "正在启动内嵌 UE Lumen…";
            // The engine can initialize while the project is read. Only show a surface for a loaded character.
            preparingFirstProjectFrame = !present;
            ShowEmbeddedSurface(present);
            embeddedFirstFrameWait.Reset();
            string userDir = Directory.CreateDirectory(Path.Combine(WorkspacePaths.UserData, "Lumen")).FullName;
            engine.Begin(EmbeddedLibrary.ResolveHostWindow(embeddedViewport.Handle),
                $"\"{options.Project}\" /Engine/Maps/Entry -game -windowed -d3d12 -sm6 -NoSplash -nop4 -nosound -unattended " +
                $"-NoEOS -NoAnalytics -NoTelemetry -NoTraceServer -NoCrashDialog -UserDir=\"{userDir}\" -abslog=\"{embeddedLog}\"");
            embeddedInitialized = true;
            embeddedViewport.Procedure = engine.Forward;
            timer.Interval = present ? 15 : 80;
            timer.Start();
        }
        catch (Exception error) { EmbeddedWorkspaceError(error); }
    }

    private void TickEmbeddedWorkspace()
    {
        if (embeddedTicking || !embeddedInitialized || embeddedFailed || viewportFailed || closing || embeddedLibrary is not { } engine)
            return;
        embeddedTicking = true;
        try
        {
            RefreshEmbeddedWorkspace();
            if (WindowState == FormWindowState.Minimized ||
                !embeddedShown && !(preparingFirstProjectFrame && CanPresentEmbeddedWorkspace && !busy && !uploading))
            {
                embeddedFirstFrameWait.Stop();
                return;
            }
            if (!embeddedReady)
                embeddedFirstFrameWait.Start();

            if (embeddedReady)
                SyncEmbeddedWorkspace(engine);
            EmbeddedLibrary.Check(engine.Tick(), "UELibrary_Tick");
            if (embeddedReady)
                return;
            var frame = engine.ReadFrameStatus();
            if (frame.Phase < 0 || frame.ErrorCode != 0)
                throw new InvalidOperationException(frame.ErrorCode == 5 ? "当前设备需要支持 DX12、SM6 和硬件光线追踪的显卡与驱动。" :
                    $"UE 无法打开预览场景，错误代码 {frame.ErrorCode}。");
            if (frame.Phase != 2)
            {
                if (embeddedFirstFrameWait.Elapsed > TimeSpan.FromSeconds(40))
                    throw new TimeoutException("内嵌 UE Lumen 等待首帧超时。");
                return;
            }
            if (frame.ProcessId != Environment.ProcessId || frame.HardwareLumen != 1 ||
                frame.Width <= 0 || frame.Height <= 0)
                throw new InvalidDataException("UE 未确认本进程的硬件 Lumen 画面。");
            if (embeddedWorkspace?.NativeFacialGrooms == true)
            {
                var groom = new EmbeddedLibrary.GroomStatus { Size = Marshal.SizeOf<EmbeddedLibrary.GroomStatus>() };
                EmbeddedLibrary.Check(engine.GetGroomStatus!(ref groom), "HumanDuckEmbedded_GetGroomStatus");
                if (groom.NativeFacialGrooms != 1 || groom.Bound != 1 || groom.StrandCount <= 0 ||
                    groom.BindingLodCount <= 0 || groom.RenderingEnabled != 1)
                    throw new InvalidDataException("UE 未确认已绑定的原生眉毛发丝。");
            }
            if (embeddedWorkspace is { AuthoredGroomSlots.Length: > 0 } wardrobe)
            {
                var components = engine.ReadGroomComponents();
                if (wardrobe.AuthoredGroomSlots.Any(slot => components.Count(groom => groom.Slot == slot &&
                        groom.Bound == 1 && groom.BindingLodCount > 0) != 1))
                    throw new InvalidDataException("UE 未确认暂存人物的全部原生毛发绑定。");
            }
            SyncEmbeddedWorkspace(engine);
            EmbeddedLibrary.Check(engine.Tick(), "UELibrary_Tick");
            embeddedReady = true;
            embeddedFirstFrameWait.Stop();
            if (preparingFirstProjectFrame)
            {
                preparingFirstProjectFrame = false;
                ShowEmbeddedSurface(true);
            }
            status.Text = EmbeddedUsesNativeGrooms ? $"内嵌 UE Lumen · 原生毛发 · {displayedName}" :
                $"内嵌 UE Lumen · {displayedName}";
            UpdateLumenPreviewCommand();
        }
        catch (Exception error) { EmbeddedWorkspaceError(error); }
        finally { embeddedTicking = false; }
    }

    private void SyncEmbeddedWorkspace(EmbeddedLibrary engine)
    {
        var light = NormalizeEmbeddedLight(SculptPreviewLighting);
        if (EmbeddedCanSetCreatorLighting && embeddedLighting != light)
        {
            EmbeddedLibrary.Check(engine.SetCreatorLighting!((int)light.Preset, light.YawDegrees,
                light.BackgroundRgb ?? -1), "HumanDuckEmbedded_SetCreatorLighting");
            embeddedLighting = light;
        }
        bool clothingVisible = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Clothing) && embeddedShapeIncludesGarments;
        if (engine.SetClothingVisibility is { } setClothing && embeddedClothingVisible != clothingVisible)
        {
            EmbeddedLibrary.Check(setClothing(clothingVisible ? 1 : 0), "HumanDuckEmbedded_SetClothingVisibility");
            embeddedClothingVisible = clothingVisible;
        }
        if (CanSetEmbeddedGroomLod)
        {
            var lod = (Lod: EmbeddedGeometryPreviewLod, Cards: viewportDisplaySettings.AlwaysUseHairCards);
            if (embeddedGroomLod != lod)
            {
                EmbeddedLibrary.Check(engine.SetGroomPreviewLod!(lod.Lod, lod.Cards ? 1 : 0),
                    "HumanDuckEmbedded_SetGroomPreviewLOD");
                embeddedGroomLod = lod;
            }
        }
        if (EmbeddedUsesNativeGrooms)
        {
            bool visible = SculptQuickClay ? sculptHairVisible || sculptBrowsVisible : EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms);
            var wardrobe = wardrobeEditor?.Rendered ?? dna?.WardrobeAppearance;
            var draft = wardrobe?.AuthoredGrooms;
            bool lashSelection = HasEmbeddedLashSelection(mouthEditor?.Rendered?.Appearance ?? surfaceEditor?.Displayed?.Mouth ?? dna?.Appearance);
            int scalp = 0;
            if (embeddedScalpBaseline is { } staged && wardrobe is not null)
                _ = TryEmbeddedScalpWardrobe(staged, EmbeddedScalpSelection(staged, wardrobe), out scalp);
            if (embeddedScalpBaseline is not null && engine.SetScalpGroomVariant is { } setScalp && embeddedScalpVariant != scalp)
            {
                EmbeddedLibrary.Check(setScalp(scalp), "HumanDuckEmbedded_SetScalpGroomVariant");
                embeddedScalpVariant = scalp;
            }
            if (embeddedGroomsVisible != visible || embeddedRenderedGroomDraft != draft ||
                embeddedRenderedLashSelection != lashSelection)
            {
                if (embeddedWorkspace is { AuthoredGroomSlots.Length: > 0 })
                {
                    EmbeddedLibrary.Check(engine.SetGroomComponentVisibility!(-1, visible ? 1 : 0),
                        "HumanDuckEmbedded_SetGroomComponentVisibility");
                    if (visible && (SculptQuickClay || embeddedHiddenGrooms.Count > 0 || wardrobe is not null))
                    {
                        var components = engine.ReadGroomComponents();
                        for (int index = 0; index < components.Length; index++)
                            if ((SculptQuickClay && !(components[index].Slot switch { AuthoredGroomSlot.Hair => sculptHairVisible,
                                    AuthoredGroomSlot.Eyebrows or AuthoredGroomSlot.Eyelashes => sculptBrowsVisible, _ => false })) ||
                                embeddedHiddenGrooms.Contains(components[index].Slot) ||
                                (wardrobe is not null && Enum.IsDefined(components[index].Slot) &&
                                    draft?[components[index].Slot] is null &&
                                    (components[index].Slot != AuthoredGroomSlot.Eyelashes || !lashSelection)))
                                EmbeddedLibrary.Check(engine.SetGroomComponentVisibility(index, 0),
                                    "HumanDuckEmbedded_SetGroomComponentVisibility");
                    }
                }
                else
                    EmbeddedLibrary.Check(engine.SetGroomVisibility!((SculptQuickClay ? sculptBrowsVisible : visible) ? 1 : 0), "HumanDuckEmbedded_SetGroomVisibility");
                embeddedGroomsVisible = visible;
                embeddedRenderedGroomDraft = draft;
                embeddedRenderedLashSelection = lashSelection;
            }
        }
        SyncEmbeddedLocalWardrobe(engine);
        SyncEmbeddedDisplay(engine);
        if (!SculptQuickClay)
            SyncEmbeddedAppearance(engine);
        bool raw = SyncEmbeddedRawScene(engine);
        var framing = (camera, ViewSize, viewportLighting.YawDegrees);
        if (embeddedFraming != framing)
        {
            if (engine.SetCameraMirror is { } setMirror)
                EmbeddedLibrary.Check(setMirror(camera.MirrorX ? 0 : 1), "HumanDuckEmbedded_SetCameraMirror");
            const float degreesPerRadian = 180 / MathF.PI;
            var eye = NativeOutfitPreview.MetaHumanNormal(camera.Eye) * 100;
            var target = NativeOutfitPreview.MetaHumanNormal(camera.Target) * 100;
            float verticalFov = camera.Lens.VerticalFovRadians(framing.Item2) * degreesPerRadian;
            var (near, far) = camera.ClipPlanes;
            float rigYaw = camera.Yaw * degreesPerRadian +
                (EmbeddedCanSetCreatorLighting ? 0 : viewportLighting.YawDegrees);
            if (engine.SetCameraProjection is { } setProjection)
            {
                var up = NativeOutfitPreview.MetaHumanNormal(camera.Up);
                EmbeddedLibrary.Check(setProjection(eye.X, eye.Y, eye.Z, target.X, target.Y, target.Z,
                    up.X, up.Y, up.Z, verticalFov, near * 100, rigYaw,
                    camera.OrthographicHeight * 100, camera.IsOrthographic ? far * 100 : 0),
                    "HumanDuckEmbedded_SetCameraProjection");
            }
            else
                EmbeddedLibrary.Check(engine.SetCamera!(eye.X, eye.Y, eye.Z, target.X, target.Y, target.Z,
                    verticalFov, near * 100, rigYaw), "HumanDuckEmbedded_SetCamera");
            embeddedFraming = framing;
        }
        if (!raw && !SyncEmbeddedGeometry(engine) && !uploading &&
            worker?.VisibleScene is { FaceRig: not null, BodyRig: not null } pose &&
            !ReferenceEquals(embeddedPoseScene, pose))
        {
            if (embeddedPoseScene is not null || !ReferenceEquals(pose, libraryLumenSource?.Neutral))
            {
                string json = UnrealLiveCharacter.DescribeLivePose(pose);
                EmbeddedLibrary.Check(engine.ApplyPose!(json, json.Length), "HumanDuckEmbedded_ApplyPose");
            }
            embeddedPoseScene = pose;
        }
        SyncEmbeddedSculptWireframe(engine, raw);
        SyncEmbeddedToolOverlay(engine);
        UpdateEmbeddedLumenCommand();
    }

    private void ShowEmbeddedSurface(bool show)
    {
        if (!show) embeddedFirstFrameWait.Stop();
        if (embeddedShown == show)
            return;
        var previousInput = CharacterToolInputSurface;
        bool transferCapture = previousInput.Capture &&
            (headDrag is not null || headLandmarkPress is not null || fusionDrag is not null || SculptStrokeActive);
        transferringEmbeddedToolCapture = transferCapture;
        try
        {
            if (!show && embeddedViewport.Capture)
                embeddedViewport.Capture = false;
            embeddedShown = show;
            viewportLayout.ShowEmbeddedLumenSurface(show);
            if (transferCapture)
            {
                var nextInput = CharacterToolInputSurface;
                nextInput.Focus();
                nextInput.Capture = true;
            }
        }
        finally { transferringEmbeddedToolCapture = false; }
        if (embeddedTimer is { } timer)
            timer.Interval = show ? 15 : 80;
        UpdateLumenPreviewCommand();
    }

    private bool CanPreviewFusionMaterials => EmbeddedFusionResult && EmbeddedCanShowRawScene;

    private bool UpdateEmbeddedLumenCommand()
    {
        viewportAuthoredGrooms.Visible = EmbeddedLumenVisible && viewportAuthoredGrooms.DropDownItems.Count > 0;
        viewportAuthoredGrooms.Enabled = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms);
        if (liveLinkedMaterials)
            return false;
        if (liveFusionMaterials || CanPreviewFusionMaterials)
        {
            bool stopping = liveUnrealCancellation?.IsCancellationRequested == true;
            string action = stopping ? "正在返回融合预览" : liveFusionMaterials
                ? liveUnrealOverlay is null ? "材质装配中 · 取消" : "返回融合预览"
                : "完整材质预览";
            string description = liveFusionMaterials ? "返回已生成的融合人物。" :
                "在 UE 中装配此人物的完整材质和毛发，准备期间可继续查看融合结果。";
            viewportLiveUnreal.Available = viewportLiveUnrealAction.Available = true;
            viewportLiveUnreal.Enabled = viewportLiveUnrealAction.Enabled = !stopping && (liveFusionMaterials || CanStartLiveUnreal);
            viewportLiveUnreal.Checked = liveUnrealOverlay is not null;
            if (viewportLiveUnrealAction.Text != action)
            {
                viewportLiveUnreal.Text = viewportLiveUnrealAction.Text = action;
                viewportLiveUnreal.ToolTipText = viewportLiveUnrealAction.ToolTipText = description;
                viewportLiveUnrealAction.AccessibleDescription = description;
            }
            return true;
        }
        if (!CanPresentEmbeddedWorkspace && !embeddedShown)
            return false;
        string? issue = EmbeddedFallbackReason;
        viewportLiveUnreal.Available = false;
        viewportLiveUnreal.Enabled = viewportLiveUnrealAction.Enabled = false;
        viewportLiveUnrealAction.Available = true;
        viewportLiveUnreal.Checked = embeddedShown;
        string label = !embeddedReady ? "Lumen 启动中" : issue is null ? "内嵌 Lumen" : "Lumen · 草稿待更新";
        if (viewportLiveUnrealAction.Text != label)
            viewportLiveUnreal.Text = viewportLiveUnrealAction.Text = label;
        string hint = issue ?? "当前工作区使用内嵌 UE 视口";
        if (viewportLiveUnrealAction.ToolTipText != hint)
        {
            viewportLiveUnreal.ToolTipText = viewportLiveUnrealAction.ToolTipText = hint;
            viewportLiveUnrealAction.AccessibleDescription = hint;
        }
        return true;
    }

    private void EmbeddedWorkspaceError(Exception error)
    {
        embeddedFailed = true;
        embeddedFirstFrameWait.Stop();
        embeddedViewport.Procedure = null;
        restorePreviewFailed?.Invoke(error);
        embeddedTimer?.Stop();
        ShowEmbeddedSurface(false);
        status.Text = $"内嵌 UE Lumen 退出 · {error.Message.Split('\n')[0]}";
        SetUnrealViewportNotice(status.Text + Environment.NewLine + "点顶部「刷新预览」重试。");
        if (embeddedLog is { } log)
        {
            try { File.WriteAllText(log + ".host-error.txt", error.ToString()); }
            catch (Exception fileError) when (fileError is IOException or UnauthorizedAccessException) { }
        }
        Draw();
    }

    private void RefreshUnrealViewport()
    {
        if (liveUnrealCancellation is not null)
        {
            if (liveUnrealSession is { } session && liveUnrealOverlay is not null)
            {
                session.RefreshRequested = true;
                status.Text = "正在请求 UE 实时预览的新画面…";
            }
            else
                status.Text = "正在等待 UE 实时预览…";
            return;
        }
        if (TryRefreshEmbeddedViewport()) return;
        if (CanStartLiveUnreal && FindLumenPreviewEditor() is { } editor)
        {
            _ = PreviewLiveUnrealAsync(editor);
            return;
        }
        string reason = LiveUnrealUnavailableReason ?? "未找到匹配的本机 UE";
        status.Text = $"当前 UE 预览无法恢复 · {reason}。可先保存，再重新打开。";
        SetUnrealViewportNotice(status.Text);
    }

    private bool TryRefreshEmbeddedViewport()
    {
        // UELibrary initializes once per process. A frame timeout can resume the existing
        // instance; a failed native Init needs the independent UE preview host.
        bool retry = embeddedFailed;
        if (retry && !embeddedInitialized && embeddedLibrary is not null) return false;
        embeddedFailed = false;
        if (embeddedRawIssue is not null) (embeddedRawIssue, embeddedRawScene) = (null, null);
        if (embeddedShapeError is not null) (embeddedShapeError, embeddedShapeScene) = (null, null);
        if (!CanPresentEmbeddedWorkspace)
        {
            embeddedFailed = retry;
            return false;
        }
        if (retry && embeddedInitialized)
        {
            embeddedReady = false;
            preparingFirstProjectFrame = true;
            embeddedFirstFrameWait.Reset();
            embeddedViewport.Procedure = embeddedLibrary!.Forward;
            embeddedTimer!.Start();
        }
        if (!embeddedInitialized) StartEmbeddedWorkspace();
        if (embeddedFailed || !embeddedInitialized || embeddedLibrary is not { } engine) return false;
        try
        {
            int previousFrame = engine.ReadFrameStatus().FrameNumber;
            TickEmbeddedWorkspace();
            if (embeddedFailed) return false;
            var frame = engine.ReadFrameStatus();
            status.Text = EmbeddedFallbackReason ?? (!EmbeddedLumenVisible ? "正在等待 UE 人物画面…" :
                frame.Phase == 2 && frame.ErrorCode == 0 && frame.FrameNumber > previousFrame
                    ? "已刷新 UE 人物预览" : "已请求刷新 UE 人物预览");
            return true;
        }
        catch (Exception error)
        {
            EmbeddedWorkspaceError(error);
            return false;
        }
    }

    private void StopEmbeddedWorkspace()
    {
        AbandonEmbeddedGeometryPreparation();
        embeddedTimer?.Dispose();
        embeddedTimer = null;
        embeddedViewport.Procedure = null;
        if (!embeddedInitialized || embeddedLibrary is not { } engine)
            return;
        embeddedInitialized = false;
        try { EmbeddedLibrary.Check(engine.Shutdown(), "UELibrary_Shutdown"); }
        catch (Exception error) { Debug.WriteLine(error); }
    }
}
