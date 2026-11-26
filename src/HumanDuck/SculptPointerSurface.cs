using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum SculptPointerPhase { Press, Move, Release, Cancel }
internal readonly record struct SculptPointerSample(SculptPointerPhase Phase, Point Point, float Pressure,
    bool Barrel, bool Eraser, bool InContact);

internal class SculptPointerSurface : Panel
{
    private const int PointerUpdate = 0x0245, PointerDown = 0x0246, PointerUp = 0x0247,
        PointerLeave = 0x024A, PointerCaptureChanged = 0x024C;
    private const uint PenType = 3, Contact = 4, Canceled = 0x8000;
    private uint? activePen;
    private long nativePenAt;
    internal Func<SculptPointerSample, bool>? SculptPointer { get; set; }

    internal SculptPointerSurface()
    {
        SetStyle(ControlStyles.Selectable, true);
    }

    internal void SendMouseDown(MouseEventArgs e) => OnMouseDown(e);
    internal void SendMouseMove(MouseEventArgs e) => OnMouseMove(e);
    internal void SendMouseUp(MouseEventArgs e) => OnMouseUp(e);
    internal void SendMouseWheel(MouseEventArgs e) => OnMouseWheel(e);
    internal void SendMouseLeave() => OnMouseLeave(EventArgs.Empty);

    protected bool ConsumeSculptPointer(ref Message message)
    {
        if (SculptPointer is not { } dispatch)
            return false;
        if (message.Msg is >= 0x0200 and <= 0x020E && Environment.TickCount64 - nativePenAt <= 200 &&
            ((unchecked((uint)GetMessageExtraInfo()) & 0xffffff80) == 0xff515700))
            return true;
        if (message.Msg is not (PointerDown or PointerUp or PointerUpdate or PointerCaptureChanged or PointerLeave))
            return false;
        uint id = unchecked((uint)message.WParam) & 0xffff;
        if (message.Msg == PointerCaptureChanged && id == activePen)
        {
            activePen = null;
            return dispatch(new(SculptPointerPhase.Cancel, default, 0, false, false, false));
        }
        if (message.Msg == PointerLeave)
        {
            if (activePen.HasValue || !GetPointerType(id, out uint type) || type != PenType)
                return false;
            SendMouseLeave();
            return false;
        }
        if (activePen is { } pointer && pointer != id)
            return false;
        if (!GetPointerPenInfo(id, out var sample) || sample.Info.Type != PenType)
            return false;
        var phase = (sample.Info.Flags & Canceled) != 0 ? SculptPointerPhase.Cancel : message.Msg switch
        {
            PointerDown => SculptPointerPhase.Press,
            PointerUp => SculptPointerPhase.Release,
            PointerUpdate when activePen is null && (sample.Info.Flags & Contact) != 0 => SculptPointerPhase.Press,
            _ => SculptPointerPhase.Move
        };
        bool consumed = phase == SculptPointerPhase.Move && activePen.HasValue && sample.Info.HistoryCount is > 1 and <= 128
            ? DispatchHistory(id, sample, dispatch) : DispatchSample(sample, phase, dispatch);
        if (consumed)
        {
            nativePenAt = Environment.TickCount64;
            if (phase == SculptPointerPhase.Press)
                activePen = id;
            else if (phase is SculptPointerPhase.Release or SculptPointerPhase.Cancel)
                activePen = null;
        }
        message.Result = 0;
        return consumed;
    }

    private unsafe bool DispatchHistory(uint id, PenInfo fallback, Func<SculptPointerSample, bool> dispatch)
    {
        uint count = fallback.Info.HistoryCount;
        PenInfo* samples = stackalloc PenInfo[(int)count];
        if (!GetPointerPenInfoHistory(id, ref count, samples) || count == 0 || count > fallback.Info.HistoryCount)
            return DispatchSample(fallback, SculptPointerPhase.Move, dispatch);
        bool consumed = false;
        for (int i = (int)count - 1; i >= 0; i--)
            consumed |= DispatchSample(samples[i], SculptPointerPhase.Move, dispatch);
        return consumed;
    }

    private bool DispatchSample(PenInfo sample, SculptPointerPhase phase, Func<SculptPointerSample, bool> dispatch) =>
        dispatch(new(phase, PointToClient(sample.Info.Pixel), (sample.Mask & 1) != 0 ? sample.Pressure / 1024f : 1f,
            (sample.Flags & 1) != 0, (sample.Flags & 6) != 0, (sample.Info.Flags & Contact) != 0));

    protected override void WndProc(ref Message message)
    {
        if (!ConsumeSculptPointer(ref message))
            ProcessViewportMessage(ref message);
    }

    protected virtual void ProcessViewportMessage(ref Message message) => base.WndProc(ref message);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        internal uint Type, Id, FrameId, Flags;
        internal nint SourceDevice, Target;
        internal Point Pixel, Himetric, PixelRaw, HimetricRaw;
        internal uint Time, HistoryCount;
        internal int InputData;
        internal uint KeyStates;
        internal ulong PerformanceCount;
        internal uint ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PenInfo
    {
        internal PointerInfo Info;
        internal uint Flags, Mask, Pressure, Rotation;
        internal int TiltX, TiltY;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerPenInfo(uint id, out PenInfo pen);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerType(uint id, out uint type);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetPointerPenInfoHistory(uint id, ref uint count, PenInfo* pen);

    [DllImport("user32.dll")]
    private static extern nint GetMessageExtraInfo();
}
