namespace HumanDuck;

internal sealed class EmbeddedSurface : SculptPointerSurface
{
    internal EmbeddedLibrary.WindowProcedure? Procedure { get; set; }
    internal int ForwardedMessages { get; private set; }

    protected override void ProcessViewportMessage(ref Message message)
    {
        const int move = 0x0003, size = 0x0005, activate = 0x0006, focus = 0x0007, blur = 0x0008;
        const int eraseBackground = 0x0014, rawInput = 0x00FF, captureChanged = 0x0215, mouseLeave = 0x02A3;
        if (Procedure is not null && message.Msg == eraseBackground)
        {
            message.Result = 1;
            return;
        }

        base.ProcessViewportMessage(ref message);
        if (Procedure is not { } forward)
            return;

        if (message.Msg is move or size or activate or focus or blur)
            _ = Forward(message, forward);
        else if (message.Msg is rawInput or captureChanged or mouseLeave or (>= 0x0100 and <= 0x0109) or (>= 0x0200 and <= 0x020E))
            message.Result = Forward(message, forward);
    }

    private nint Forward(Message message, EmbeddedLibrary.WindowProcedure procedure)
    {
        ForwardedMessages++;
        return procedure(message.HWnd, (uint)message.Msg, (nuint)message.WParam, message.LParam);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Procedure is null)
            base.OnPaintBackground(e);
    }
}
