using System.Diagnostics;
using System.Reflection;

internal static class Program
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    // Run beside a test installation. Both inputs and frame captures stay outside the release.
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 2;
        bool openFile = args[0] == "--open-file";
        var files = openFile ? new[] { Path.GetFullPath(args[1]) } : args.Take(2).Select(Path.GetFullPath).ToArray();
        string output = Directory.CreateDirectory(args[2]).FullName;
        var application = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "HumanDuck.dll"));
        int index = 0, frameRequested = -1;
        bool dropped = openFile, passed = false;
        var elapsed = Stopwatch.StartNew();
        Application.Idle += Observe;
        application.EntryPoint!.Invoke(null, new object[] { openFile ? files : Array.Empty<string>() });
        return passed ? 0 : 1;

        void Observe(object? sender, EventArgs e)
        {
            var main = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.GetType().FullName == "HumanDuck.MainForm");
            if (main is null) return;
            Application.Idle -= Observe;
            var timer = new System.Windows.Forms.Timer { Interval = 125 };
            timer.Tick += (_, _) =>
            {
                try
                {
                    string status = ((ToolStripStatusLabel)Get(main, "status")!).Text ?? "";
                    if ((bool)Get(main, "embeddedFailed")! || elapsed.Elapsed.TotalSeconds > 100)
                        throw new InvalidOperationException(status + " | " + Get(main, "embeddedLog"));
                    var surface = (Control)Get(main, "embeddedViewport")!;
                    var start = (Control)Get(main, "startPage")!;
                    if (!dropped)
                    {
                        if (index == 0 && (!start.Visible || Get(main, "scene") is not null || Get(main, "embeddedLibrary") is not null))
                            throw new InvalidOperationException("Expected an empty workspace before the first import.");
                        var target = index == 0 ? start : surface;
                        var data = new DataObject(DataFormats.FileDrop, new[] { files[index] });
                        var drag = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
                        typeof(Control).GetMethod("OnDragEnter", Members)!.Invoke(target, new object[] { drag });
                        if (drag.Effect != DragDropEffects.Copy) throw new InvalidOperationException("Drop was rejected.");
                        dropped = true;
                        typeof(Control).GetMethod("OnDragDrop", Members)!.Invoke(target, new object[] { drag });
                        return;
                    }
                    if (!(bool)Get(main, "embeddedReady")! || !(bool)Get(main, "embeddedRawVisible")! || !surface.Visible ||
                        main.Text != "Human鸭 — " + Path.GetFileName(files[index])) return;
                    var engine = Get(main, "embeddedLibrary")!;
                    var frame = engine.GetType().GetMethod("ReadFrameStatus", Members)!.Invoke(engine, null)!;
                    if ((int)Get(frame, "HardwareLumen")! != 1 || (int)Get(frame, "ProcessId")! != Environment.ProcessId ||
                        (int)Get(frame, "Phase")! != 2 || (int)Get(frame, "ErrorCode")! != 0)
                        throw new InvalidOperationException("Embedded UE hardware Lumen did not confirm its host frame.");
                    int current = (int)Get(frame, "FrameNumber")!;
                    if (frameRequested < 0)
                    {
                        if (Call(engine, "RequestCapture", 5) != 0) throw new InvalidOperationException("Capture request failed.");
                        frameRequested = current;
                        return;
                    }
                    if (current < frameRequested + 7) return;
                    string png = Path.Combine(output, $"frame-{index + 1}.png");
                    if (Call(engine, "Capture", png) != 0) return;
                    using var picture = new Bitmap(png);
                    int foreground = 0;
                    for (int y = 0; y < picture.Height; y += 3)
                    {
                        var left = picture.GetPixel(0, y);
                        var right = picture.GetPixel(picture.Width - 1, y);
                        for (int x = 0; x < picture.Width; x += 3)
                        {
                            var color = picture.GetPixel(x, y);
                            bool matches = openFile ? Distance(color, left) > 65 && Distance(color, right) > 65 :
                                index == 0 ? color.R > color.G + 35 && color.R > color.B + 35 :
                                color.G > color.R + 35 && color.G > color.B + 35;
                            if (matches) foreground++;
                        }
                    }
                    if (foreground < 100) throw new InvalidDataException($"Expected visible imported geometry in {png}, found {foreground} matching pixels.");
                    Console.WriteLine($"Import {index + 1}: PID {Environment.ProcessId}, HW Lumen, frame {current}, {picture.Width}x{picture.Height}, {foreground} matching pixels.");
                    if (++index < files.Length)
                    {
                        frameRequested = -1;
                        dropped = false;
                        elapsed.Restart();
                        return;
                    }
                    using var process = Process.GetCurrentProcess();
                    var modules = process.Modules.Cast<ProcessModule>().ToArray();
                    CheckLocation(modules.Single(m => m.ModuleName == "HumanDuckEmbeddedPreviewLibrary-Win64-Shipping.dll").FileName, "Lumen");
                    CheckLocation(modules.Single(m => m.ModuleName == "coreclr.dll").FileName, "shared/Microsoft.NETCore.App");
                    CheckLocation(typeof(Form).Assembly.Location, "shared/Microsoft.WindowsDesktop.App");
                    passed = true;
                    timer.Stop();
                    main.BeginInvoke(main.Close);
                }
                catch (Exception error) { Console.Error.WriteLine(error); Environment.Exit(1); }
            };
            timer.Start();
        }
    }

    private static int Distance(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

    private static void CheckLocation(string path, string relativeDirectory)
    {
        string expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, relativeDirectory)) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Loaded a dependency from outside the distribution: " + path);
        Console.WriteLine("Loaded " + path);
    }

    private static object? Get(object owner, string name) => owner.GetType().GetField(name, Members)!.GetValue(owner);
    private static int Call(object engine, string name, object argument) =>
        (int)((Delegate)engine.GetType().GetProperty(name, Members)!.GetValue(engine)!).DynamicInvoke(argument)!;
}
