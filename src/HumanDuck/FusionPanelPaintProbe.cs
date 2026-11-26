namespace HumanDuck;

// Verification only. Count native paints, including edits and combo boxes that bypass Control.Paint.
internal sealed class FusionPanelPaintProbe : IDisposable
{
    internal sealed class Count
    {
        public int Paints { get; set; }
        public int Erases { get; set; }
        public int Layouts { get; set; }
        public int EnabledChanges { get; set; }
    }

    private sealed class Window(Control control, Count count) : NativeWindow, IDisposable
    {
        internal void Attach()
        {
            AssignHandle(control.Handle);
            control.Layout += Layout;
            control.EnabledChanged += Enabled;
        }

        private void Layout(object? sender, LayoutEventArgs args) => count.Layouts++;
        private void Enabled(object? sender, EventArgs args) => count.EnabledChanges++;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x000F) count.Paints++;
            if (m.Msg == 0x0014) count.Erases++;
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            control.Layout -= Layout;
            control.EnabledChanged -= Enabled;
            ReleaseHandle();
        }
    }

    private readonly List<Window> windows = [];
    internal Dictionary<string, Count> Counts { get; } = [];

    internal FusionPanelPaintProbe(FusionPanel panel, FusionDataPanel inspector)
    {
        var board = panel.PresetBoard;
        Watch(panel, "leftControls");
        Watch(board, "board");
        Watch(board.Ring, "ring");
        Watch(board.Gallery, "gallery");
        Watch(inspector, "inspector");

        void Watch(Control control, string group)
        {
            if (!control.Visible || !control.IsHandleCreated) return;
            if (control == board && group != "board") return;
            if ((control == board.Ring && group != "ring") || (control == board.Gallery && group != "gallery")) return;
            if (group == "inspector" && control is NumericUpDown) group = "percent";
            if (group == "ring" && control != board.Ring) group = "ringChildren";
            if (!Counts.TryGetValue(group, out var count)) Counts[group] = count = new();
            var window = new Window(control, count);
            window.Attach();
            windows.Add(window);
            foreach (Control child in control.Controls) Watch(child, group);
        }
    }

    public void Dispose()
    {
        foreach (var window in windows) window.Dispose();
    }
}
