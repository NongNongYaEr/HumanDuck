using System.ComponentModel;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed class EmbeddedLibrary
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Status
    {
        internal int Size, Phase, ProcessId, HardwareLumen, Width, Height, FrameNumber, ErrorCode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GroomStatus
    {
        internal int Size, NativeFacialGrooms, Bound, Visible, GroupCount, StrandCount, BindingLodCount, RenderingEnabled;
    }

    internal enum GroomGeometry { None, Strands, Cards, Meshes }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GroomComponentStatus
    {
        internal int Size;
        internal AuthoredGroomSlot Slot;
        internal int Bound, Visible, GroupCount, StrandCount, BindingLodCount, RenderingEnabled;
        internal GroomGeometry Geometry;
        internal int Lod;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int Init(nint instance, nint window, [MarshalAs(UnmanagedType.LPWStr)] string commandLine);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int Step();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadStatus(ref Status status);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int SetCameraMirrorFlag(int enabled);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int MoveCamera(float yawDeltaDegrees, float pitchDeltaDegrees, float zoomDelta);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateCamera(float eyeX, float eyeY, float eyeZ, float targetX, float targetY, float targetZ,
        float verticalFovDegrees, float nearCm, float rigYawDegrees);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateCameraProjection(float eyeX, float eyeY, float eyeZ, float targetX, float targetY, float targetZ,
        float upX, float upY, float upZ, float verticalFovDegrees, float nearCm, float rigYawDegrees,
        float orthographicHeightCm, float orthographicFarCm);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int QueueCapture(int delayFrames);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int WriteCapture([MarshalAs(UnmanagedType.LPWStr)] string pngPath);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdatePose([MarshalAs(UnmanagedType.LPWStr)] string pose, int charCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateShape([MarshalAs(UnmanagedType.LPWStr)] string shapePath, long revision);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateShapeBytes(byte* bytes, int byteCount, long revision);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate long ReadShapeRevision();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadGroomStatus(ref GroomStatus status);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateGroomVisibility(int visible);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadGroomComponentStatus(int index, ref GroomComponentStatus status);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateGroomComponentVisibility(int index, int visible);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateGroomPreviewLod(int lod, int useCards);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateCreatorLighting(int preset, float yaw, int backgroundRgb);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateDisplay(int mode, int resolutionPercent, int directShadows);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateSculptWireframe(int enabled, float pixels, uint rgb,
        System.Numerics.Vector3* points, int pointCount, SculptMeshEdge* edges, int edgeCount);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ToolLine(float X1, float Y1, float X2, float Y2);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct ToolMarker(float X, float Y, int Style);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateToolOverlay(ToolLine* lines, int lineCount, ToolMarker* markers, int markerCount);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct LocalMeshVertex(float X, float Y, float Z, float Nx, float Ny, float Nz,
        float R, float G, float B);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateLocalMesh(int slot, LocalMeshVertex* vertices, int vertexCount,
        uint* indices, int indexCount);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int UpdateLocalMeshVisibility(int replaceMask, int visibleMask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateMaterialTexture(int slot, int mode, int width, int height, byte* rgba, int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal unsafe delegate int UpdateMaterialTextureWithEncoding(int slot, int mode, int width, int height, byte* rgba,
        int size, int cavityVisibility);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadMaterialScalar(int slot, out float value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadEye(int right, out int mask, out int normal, out float scleraRed, out float scleraGreen,
        out float scleraBlue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadEyelashStyle(out float melanin, out float redness, out float roughness);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadSkinToneGain(int body, out float red, out float green, out float blue);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadSkinScalar(int body, string name, out float value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadBodyDetail(out int index);

    private const uint SearchDllLoadDirectory = 0x00000100;
    private const uint SearchDefaultDirectories = 0x00001000;
    private readonly nint module;
    private readonly ICollection<string>? boundExports;
    private Init Initialize { get; }
    internal Step Tick { get; }
    internal WindowProcedure Forward { get; }
    internal Step Shutdown { get; }
    private ReadStatus GetStatus { get; }
    internal MoveCamera Orbit { get; }
    internal SetCameraMirrorFlag? SetCameraMirror { get; }
    internal UpdateCamera? SetCamera { get; }
    internal UpdateCameraProjection? SetCameraProjection { get; }
    internal QueueCapture? RequestCapture { get; }
    internal WriteCapture Capture { get; }
    internal UpdatePose? ApplyPose { get; }
    internal UpdateShape? ApplyShape { get; }
    internal UpdateShapeBytes? ApplyShapeBytes { get; }
    internal ReadShapeRevision? GetShapeRevision { get; }
    internal ReadGroomStatus? GetGroomStatus { get; }
    internal UpdateGroomVisibility? SetGroomVisibility { get; }
    internal Step? GetGroomComponentCount { get; }
    internal ReadGroomComponentStatus? GetGroomComponentStatus { get; }
    internal UpdateGroomComponentVisibility? SetGroomComponentVisibility { get; }
    internal UpdateGroomPreviewLod? SetGroomPreviewLod { get; }
    internal UpdateGroomVisibility? SetScalpGroomVariant { get; }
    internal Step? GetScalpGroomVariant { get; }
    internal UpdateGroomVisibility? SetClothingVisibility { get; }
    internal UpdateCreatorLighting? SetCreatorLighting { get; }
    internal UpdateDisplay? SetDisplay { get; }
    internal UpdateSculptWireframe? SetSculptWireframe { get; }
    internal bool SupportsSculptClay { get; }
    internal UpdateGroomVisibility? SetHeadOnly { get; }
    internal UpdateToolOverlay? SetToolOverlay { get; }
    internal UpdatePose? SetAppearance { get; }
    internal UpdatePose? SetScalpGroomStyle { get; }
    internal Step? GetEyelashGroomVariant { get; }
    internal UpdateGroomVisibility? SetEyelashGroomVariant { get; }
    internal UpdatePose? SetEyelashGroomStyle { get; }
    internal ReadEyelashStyle? GetEyelashGroomStyle { get; }
    internal ReadEye? GetEye { get; }
    internal UpdateMaterialTexture? SetMaterialTexture { get; }
    internal UpdateMaterialTextureWithEncoding? SetMaterialTextureWithEncoding { get; }
    internal ReadMaterialScalar? GetMaterialScalar { get; }
    internal ReadSkinToneGain? GetSkinToneGain { get; }
    internal ReadSkinScalar? GetSkinScalar { get; }
    internal ReadBodyDetail? GetBodyDetail { get; }
    internal Step? GetUnboundTextures { get; }
    internal Step? GetUnboundAppearance { get; }
    internal UpdateLocalMesh? SetLocalMesh { get; }
    internal UpdateLocalMeshVisibility? SetLocalMeshVisibility { get; }
    internal UpdateGroomVisibility? SetRawMeshVisible { get; }

    internal EmbeddedLibrary(string path, ICollection<string>? boundExports = null)
    {
        this.boundExports = boundExports;
        module = LoadLibraryExW(path, 0, SearchDllLoadDirectory | SearchDefaultDirectories);
        if (module == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not load the UELibrary project DLL: {path}");
        // Unreal's global native registrations own the module for the lifetime of this isolated process.
        Initialize = Export<Init>("UELibrary_InitW");
        Tick = Export<Step>("UELibrary_Tick");
        Forward = Export<WindowProcedure>("UELibrary_WndProc");
        Shutdown = Export<Step>("UELibrary_Shutdown");
        GetStatus = Export<ReadStatus>("HumanDuckEmbedded_GetStatus");
        Orbit = Export<MoveCamera>("HumanDuckEmbedded_Orbit");
        Capture = Export<WriteCapture>("HumanDuckEmbedded_Capture");
        SetCameraMirror = OptionalExport<SetCameraMirrorFlag>("HumanDuckEmbedded_SetCameraMirror");
        SetCamera = OptionalExport<UpdateCamera>("HumanDuckEmbedded_SetCamera");
        SetCameraProjection = OptionalExport<UpdateCameraProjection>("HumanDuckEmbedded_SetCameraProjection");
        RequestCapture = OptionalExport<QueueCapture>("HumanDuckEmbedded_RequestCapture");
        ApplyPose = OptionalExport<UpdatePose>("HumanDuckEmbedded_ApplyPose");
        ApplyShape = OptionalExport<UpdateShape>("HumanDuckEmbedded_ApplyShape");
        ApplyShapeBytes = OptionalExport<UpdateShapeBytes>("HumanDuckEmbedded_ApplyShapeBytes");
        GetShapeRevision = OptionalExport<ReadShapeRevision>("HumanDuckEmbedded_GetShapeRevision");
        GetGroomStatus = OptionalExport<ReadGroomStatus>("HumanDuckEmbedded_GetGroomStatus");
        SetGroomVisibility = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetGroomVisibility");
        GetGroomComponentCount = OptionalExport<Step>("HumanDuckEmbedded_GetGroomComponentCount");
        GetGroomComponentStatus = OptionalExport<ReadGroomComponentStatus>("HumanDuckEmbedded_GetGroomComponentStatus");
        SetGroomComponentVisibility = OptionalExport<UpdateGroomComponentVisibility>("HumanDuckEmbedded_SetGroomComponentVisibility");
        SetGroomPreviewLod = OptionalExport<UpdateGroomPreviewLod>("HumanDuckEmbedded_SetGroomPreviewLOD");
        SetScalpGroomVariant = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetScalpGroomVariant");
        GetScalpGroomVariant = OptionalExport<Step>("HumanDuckEmbedded_GetScalpGroomVariant");
        SetClothingVisibility = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetClothingVisibility");
        SetCreatorLighting = OptionalExport<UpdateCreatorLighting>("HumanDuckEmbedded_SetCreatorLighting");
        SetDisplay = OptionalExport<UpdateDisplay>("HumanDuckEmbedded_SetDisplay");
        SetSculptWireframe = OptionalExport<UpdateSculptWireframe>("HumanDuckEmbedded_SetSculptWireframe");
        SupportsSculptClay = OptionalExport<Step>("HumanDuckEmbedded_SculptClayVersion")?.Invoke() >= 1;
        SetHeadOnly = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetHeadOnly");
        SetToolOverlay = OptionalExport<UpdateToolOverlay>("HumanDuckEmbedded_SetToolOverlay");
        SetAppearance = OptionalExport<UpdatePose>("HumanDuckEmbedded_SetAppearance");
        SetScalpGroomStyle = OptionalExport<UpdatePose>("HumanDuckEmbedded_SetScalpGroomStyle");
        GetEyelashGroomVariant = OptionalExport<Step>("HumanDuckEmbedded_GetEyelashGroomVariant");
        SetEyelashGroomVariant = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetEyelashGroomVariant");
        SetEyelashGroomStyle = OptionalExport<UpdatePose>("HumanDuckEmbedded_SetEyelashGroomStyle");
        GetEyelashGroomStyle = OptionalExport<ReadEyelashStyle>("HumanDuckEmbedded_GetEyelashGroomStyle");
        GetEye = OptionalExport<ReadEye>("HumanDuckEmbedded_GetEye");
        SetMaterialTexture = OptionalExport<UpdateMaterialTexture>("HumanDuckEmbedded_SetTexture");
        SetMaterialTextureWithEncoding = OptionalExport<UpdateMaterialTextureWithEncoding>("HumanDuckEmbedded_SetTextureWithEncoding");
        GetMaterialScalar = OptionalExport<ReadMaterialScalar>("HumanDuckEmbedded_GetMaterialScalar");
        GetSkinToneGain = OptionalExport<ReadSkinToneGain>("HumanDuckEmbedded_GetSkinToneGain");
        GetSkinScalar = OptionalExport<ReadSkinScalar>("HumanDuckEmbedded_ReadSkinScalar");
        GetBodyDetail = OptionalExport<ReadBodyDetail>("HumanDuckEmbedded_ReadBodyDetail");
        GetUnboundTextures = OptionalExport<Step>("HumanDuckEmbedded_GetUnboundTextures");
        GetUnboundAppearance = OptionalExport<Step>("HumanDuckEmbedded_GetUnboundAppearance");
        SetLocalMesh = OptionalExport<UpdateLocalMesh>("HumanDuckEmbedded_SetLocalMesh");
        SetLocalMeshVisibility = OptionalExport<UpdateLocalMeshVisibility>("HumanDuckEmbedded_SetLocalMeshVisibility");
        SetRawMeshVisible = OptionalExport<UpdateGroomVisibility>("HumanDuckEmbedded_SetRawMeshVisible");
    }

    internal GroomComponentStatus[] ReadGroomComponents()
    {
        int count = GetGroomComponentCount?.Invoke() ?? -1;
        if (count is < 0 or > 32 || GetGroomComponentStatus is not { } read)
            throw new InvalidDataException("内嵌 UE 的 Groom 状态接口不可用。");
        var result = new GroomComponentStatus[count];
        int size = Marshal.SizeOf<GroomComponentStatus>();
        for (int index = 0; index < result.Length; index++)
        {
            result[index].Size = size;
            Check(read(index, ref result[index]), "HumanDuckEmbedded_GetGroomComponentStatus");
            if (result[index].Size != size)
                throw new InvalidDataException("内嵌 UE 的 Groom 状态接口版本不匹配。");
        }
        return result;
    }

    internal void Begin(HostWindow window, string commandLine) =>
        Check(Initialize(window.Instance, window.Handle, commandLine), "UELibrary_InitW");

    internal Status ReadFrameStatus()
    {
        int size = Marshal.SizeOf<Status>();
        var status = new Status { Size = size };
        Check(GetStatus(ref status), "HumanDuckEmbedded_GetStatus");
        if (status.Size != size)
            throw new InvalidDataException("UE Lumen 运行时的帧状态接口版本不匹配。");
        return status;
    }

    internal static HostWindow ResolveHostWindow(nint handle)
    {
        nint instance = GetModuleHandleW(null);
        uint thread = GetWindowThreadProcessId(handle, out uint process);
        if (instance == 0 || handle == 0 || process != Environment.ProcessId || thread != GetCurrentThreadId() ||
            Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("UE 视口窗口必须属于当前进程的 STA 界面线程。");
        return new(instance, handle, thread, process);
    }

    internal readonly record struct HostWindow(nint Instance, nint Handle, uint ThreadId, uint ProcessId);

    internal static void Check(int result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"{operation} returned {result}.");
    }

    private T Export<T>(string name) where T : Delegate => OptionalExport<T>(name) ??
        throw new EntryPointNotFoundException($"The loaded project DLL does not export {name}.");

    private T? OptionalExport<T>(string name) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(module, name, out nint address))
            return null;
        var callback = Marshal.GetDelegateForFunctionPointer<T>(address);
        boundExports?.Add(name);
        return callback;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string path, nint reserved, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
