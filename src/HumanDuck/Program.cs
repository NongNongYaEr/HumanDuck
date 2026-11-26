using System.Text.Json;

namespace HumanDuck;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args is ["--open-library-character-embedded", var embeddedRoot, var embeddedId, var runtimeDirectory, var logDirectory] &&
            Guid.TryParseExact(embeddedId, "N", out var embeddedCharacter) && Path.IsPathFullyQualified(embeddedRoot))
        {
            var options = EmbeddedWorkspaceOptions.Load(runtimeDirectory, logDirectory);
            return RunWithLibraryCharacter(args[0], new CharacterLibrary(embeddedRoot), embeddedCharacter, options);
        }
        if (args is ["--open-fit-project-embedded", var project, var runtime, var logs] &&
            FitProject.IsProject(project) && File.Exists(project))
        {
            using var form = new MainForm();
            form.EnableEmbeddedWorkspace(EmbeddedWorkspaceOptions.Load(runtime, logs));
            form.Shown += async (_, _) => { await Task.Yield(); await form.LoadModelAsync(project); };
            Application.Run(form);
            return 0;
        }
        if (args is ["--fit-glb", var glbTemplate, var glbSource, var glbOutput, var glbReport])
            return FitGlb(glbTemplate, glbSource, glbOutput, glbReport, false);
        if (args is ["--fit-head", var donor, var obj, var binding, var fitted, var fitReport])
            return FitHead(donor, obj, binding, fitted, fitReport);
        if (args is ["--verify", var fixture, var report, var mode])
            return Verify(fixture, report, mode);
        if (args is ["--open-library-character" or "--open-body-parameters" or "--open-library-character-live", var libraryRoot, var characterId] &&
            Guid.TryParseExact(characterId, "N", out var id) && Path.IsPathFullyQualified(libraryRoot))
            return RunWithLibraryCharacter(args[0], new CharacterLibrary(libraryRoot), id);
        string? startupFile = null;
        if (args.Length != 0)
        {
            if (args is not [var input] || !File.Exists(input) ||
                Path.GetExtension(input).ToLowerInvariant() is not (".glb" or ".dna" or ".hduck"))
                return StartupError("请选择已有的 GLB、DNA 或 .hduck 文件。", 2);
            startupFile = Path.GetFullPath(input);
        }
        using var workspace = new MainForm();
        try
        {
            if (EmbeddedWorkspaceOptions.Packaged() is { } packaged)
                workspace.EnableEmbeddedWorkspace(packaged);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return StartupError("请完整解压内嵌 Lumen 运行时。\n" + error.Message, 1);
        }
        if (startupFile is { } file)
            workspace.Shown += async (_, _) => { await Task.Yield(); workspace.OpenUserModel(file); };
        Application.Run(workspace);
        return 0;
    }

    private static int StartupError(string message, int exitCode)
    {
        using var stderr = Console.OpenStandardError();
        if (Console.IsErrorRedirected && stderr != Stream.Null)
        {
            using var writer = new StreamWriter(stderr, new System.Text.UTF8Encoding(false));
            writer.WriteLine(message);
        }
        else
        {
            Console.Error.WriteLine(message);
            using var notice = new StudioNoticeDialog("无法打开工作区", message) { StartPosition = FormStartPosition.CenterScreen };
            notice.ShowDialog();
        }
        return exitCode;
    }

    private static int RunWithLibraryCharacter(string command, CharacterLibrary library, Guid id,
        EmbeddedWorkspaceOptions? embedded = null)
    {
        using var loadCancellation = new CancellationTokenSource();
        var prepared = MainForm.PreloadLibraryCharacterAsync(library, id, loadCancellation.Token);
        bool adopted = false;
        try
        {
            using var form = new MainForm(library: library);
            if ((embedded ?? EmbeddedWorkspaceOptions.Packaged()) is { } options)
                form.EnableEmbeddedWorkspace(options);
            bool startLive = command == "--open-library-character-live";
            if (startLive)
                form.AutoLumenPreviewOverride = false;
            form.Shown += async (_, _) =>
            {
                await Task.Yield();
                if (form.OpenPreloadedLibraryCharacterAsync(id, loadCancellation, prepared) is not { } opening)
                    return;
                adopted = true;
                await opening;
                if (startLive)
                {
                    form.AutoLumenPreviewOverride = null;
                    _ = form.PreviewLiveUnrealAsync();
                }
                if (command == "--open-body-parameters" && form.CurrentWholeCharacter is not null)
                {
                    await form.SelectCharacterToolAsync(CharacterTool.Body);
                    if (form.BodyEditMeasurements.HasValue)
                        form.Text += " · 新版身体参数";
                }
            };
            Application.Run(form);
            return 0;
        }
        finally
        {
            if (!adopted)
            {
                loadCancellation.Cancel();
                try { prepared.GetAwaiter().GetResult().Dispose(); }
                catch (Exception) { } // The startup read was never handed to the window.
            }
        }
    }

    private static int FitGlb(string template, string glb, string output, string report, bool cancel)
    {
        try
        {
            using var document = DnaDocument.Open(template);
            using var cancellation = new CancellationTokenSource();
            var fit = document.FitGlb(glb, output, cancellation.Token,
                cancel ? new CancelAtMesh(cancellation) : null);
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = true, fit }));
            return 0;
        }
        catch (OperationCanceledException) when (cancel)
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = true, cancelled = true }));
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = false, error = error.Message }));
            return 1;
        }
    }

    private static int FitHead(string donor, string obj, string binding, string fitted, string report)
    {
        try
        {
            using var template = DnaDocument.Open(donor);
            template.FitHead(obj, binding, fitted, CancellationToken.None);
            using var output = DnaDocument.Open(fitted);
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                success = true, obj = Path.GetFileName(obj), file = Path.GetFileName(fitted),
                output.Metadata.LodCount, controls = output.Metadata.Controls.Length,
                output.Metadata.BlendShapeCount, output.Metadata.VertexCount,
                polygonsAndPositionsVerified = true
            }));
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = false, error = error.Message }));
            return 1;
        }
    }

    private static int Verify(string fixture, string report, string mode)
    {
        try
        {
            using var cancellation = new CancellationTokenSource();
            var scene = GlbReader.Read(fixture, cancellation.Token,
                mode == "cancel" ? new CancelAtMesh(cancellation) : null);
            uint? pixels = null;
            uint? resizedPixels = null;
            bool? warp = null;
            if (mode is "gpu" or "warp" or "worker")
            {
                using var window = new Form { ClientSize = new Size(320, 240) };
                using var panel = new Panel { Dock = DockStyle.Fill };
                window.Controls.Add(panel);
                if (mode == "worker")
                {
                    VerifyWorker(panel, scene);
                }
                else
                {
                    using var viewport = new NativeViewport(panel.Handle, mode == "warp");
                    var camera = Camera.Fit(scene, panel.ClientSize);
                    if (viewport.Draw(panel.ClientSize, camera, readback: true) != 0)
                        throw new InvalidOperationException("空场景未正确清屏。");
                    viewport.Upload(scene);
                    pixels = viewport.Draw(panel.ClientSize, camera, readback: true);
                    if (pixels < 32)
                        throw new InvalidOperationException("DX12 回读中没有可辨认的网格像素。");
                    try
                    {
                        viewport.Upload(scene with { Indices = [] });
                        throw new InvalidDataException("视口接受了无效的替换场景。");
                    }
                    catch (InvalidOperationException)
                    {
                        if (viewport.Draw(panel.ClientSize, camera, readback: true) != pixels)
                            throw new InvalidDataException("替换失败后上一份网格未保留。");
                    }
                    var resized = new Size(260, 180);
                    resizedPixels = viewport.Draw(resized, camera.Orbit(new(10, 8)), readback: true);
                    if (resizedPixels < 32)
                        throw new InvalidDataException("调整尺寸并环绕后网格丢失。");
                    warp = viewport.IsWarp;
                }
            }
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                success = true,
                vertices = scene.Vertices.Length,
                triangles = scene.Indices.Length / 3,
                parts = scene.Parts,
                minimum = new[] { scene.Minimum.X, scene.Minimum.Y, scene.Minimum.Z },
                maximum = new[] { scene.Maximum.X, scene.Maximum.Y, scene.Maximum.Z },
                scene.Warnings,
                foregroundPixels = pixels,
                resizedPixels,
                warp
            }));
            return 0;
        }
        catch (OperationCanceledException) when (mode == "cancel")
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = true, cancelled = true }));
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = false, error = error.Message }));
            return 1;
        }
    }

    private sealed class CancelAtMesh(CancellationTokenSource cancellation) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value)
        {
            if (value.Percent is 54 or 55)
                cancellation.Cancel();
        }
    }

    private static void VerifyWorker(Panel panel, Scene scene)
    {
        using var loop = new ApplicationContext();
        var size = panel.ClientSize;
        var window = panel.Handle;
        Task? verification = null;
        void Start(object? sender, EventArgs e)
        {
            Application.Idle -= Start;
            verification = Exercise();
        }
        async Task Exercise()
        {
            var worker = new ViewportWorker(window, _ => { });
            try
            {
                var camera = Camera.Fit(scene, size);
                await worker.ShowAsync(scene, size, camera);
                await worker.ShowAsync(scene, size, camera.Orbit(new(10, 8)));
            }
            finally
            {
                await worker.StopAsync();
                loop.ExitThread();
            }
        }
        Application.Idle += Start;
        Application.Run(loop);
        (verification ?? throw new InvalidOperationException("后台视口验证未启动。")).GetAwaiter().GetResult();
    }
}
