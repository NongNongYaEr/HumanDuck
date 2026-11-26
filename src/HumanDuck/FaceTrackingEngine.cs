using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal sealed class FaceTrackingEngine(string helper, string runtime, string detector, string tracker)
{
    private const string HelperName = "HumanDuck.FaceTracking.exe";
    private const string Plugins = "Plugins/MetaHuman/";

    internal static FaceTrackingEngine? Find(string? configuredEditor)
    {
        string helper = Path.Combine(AppContext.BaseDirectory, HelperName);
        if (!File.Exists(helper) || UnrealIdentityImport.FindLocalEditor(configuredEditor) is not { } editor)
            return null;
        string engine = Path.GetFullPath("../..", Path.GetDirectoryName(editor)!);
        string runtime = Path.Combine(engine, "Plugins/NNE/NNERuntimeORT/Binaries/ThirdParty/Onnxruntime/Win64/onnxruntime.dll");
        string detector = Path.Combine(engine, Plugins, "MetaHumanCoreTechLib/Content/GenericTracker/FaceDetector.uasset");
        string tracker = Path.Combine(engine, Plugins, "MetaHumanAnimator/Content/GenericTracker/FaceTracker.uasset");
        return File.Exists(runtime) && File.Exists(detector) && File.Exists(tracker)
            ? new(helper, runtime, detector, tracker) : null;
    }

    internal static FaceTrackingFrame FrameFor(FitComparison fit)
    {
        Vector3 minimum = fit.Source.Minimum, maximum = fit.Source.Maximum;
        if ((maximum - minimum).Y > .75f)
        {
            var mesh = fit.Neutral.Parts.FirstOrDefault(part => part.Node == "head_lod0_mesh") ??
                throw new InvalidDataException("拟合结果缺少可用于取景的头部。");
            minimum = new(float.PositiveInfinity);
            maximum = new(float.NegativeInfinity);
            for (int i = mesh.FirstIndex; i < mesh.FirstIndex + mesh.IndexCount; i++)
            {
                var position = fit.Neutral.Vertices[fit.Neutral.Indices[i]].Position;
                minimum = Vector3.Min(minimum, position);
                maximum = Vector3.Max(maximum, position);
            }
        }
        float radius = Vector3.Distance(minimum, maximum) / 2;
        return new((minimum + maximum) / 2, radius, radius * MathF.Sqrt(1.8f * 1.8f + .2f * .2f),
            0, MathF.Atan2(.2f, 1.8f), 35);
    }

    internal async Task<FaceTrackingArchive> TraceAsync(FitComparison fit, IntPtr viewport, string image, string report,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        var frame = FrameFor(fit);
        if (!frame.IsValid)
            throw new InvalidDataException("头部取景范围无效。");
        progress.Report(new(9, "从正面取景原始头部"));
        string sourceHash = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var view = new NativeViewport(viewport);
            view.Upload(fit.Source);
            var size = FaceTrackingFrame.ImageSize;
            uint triangles = view.Draw(size, frame.Camera, capture: true, appearance: ViewportAppearance.Clay,
                lighting: new(ViewportLighting.Studio, BackgroundRgb: 0x808080));
            if (triangles < 1000)
                throw new InvalidDataException("原始头部在取景范围内可见的三角面太少。");
            view.SaveLastFrame(size, image);
            return FitProject.HashFile(fit.SourceFile, token);
        }, token).ConfigureAwait(false);

        progress.Report(new(44, "在本机识别眼睑、唇线和鼻唇沟"));
        var info = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(image)!
        };
        foreach (string argument in new[] { runtime, detector, tracker, report, image })
            info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using Process process = Process.Start(info) ?? throw new IOException("无法启动本机面部追踪。");
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException("本机面部追踪超时。");
        }
        string errors = await stderr.ConfigureAwait(false);
        await stdout.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"本机面部追踪失败。{errors.Trim()}");

        token.ThrowIfCancellationRequested();
        progress.Report(new(88, "校验曲线与源画面"));
        var output = new FileInfo(report);
        if (!output.Exists || output.Length is < 2 or > 1024 * 1024)
            throw new InvalidDataException("本机追踪结果长度无效。");
        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(report, token).ConfigureAwait(false));
        var views = json.RootElement.GetProperty("views");
        if (views.GetArrayLength() != 1)
            throw new InvalidDataException("本机追踪返回的取景数量无效。");
        var result = views[0];
        if (!result.GetProperty("accepted").GetBoolean())
            throw new InvalidDataException("原始网格的正面取景未识别到面部特征。");
        var regions = result.GetProperty("regions");
        var curves = FaceTrackingLayout.Curves.Select(curve => curve.Read(regions)).ToArray();
        _ = new ContourDraft(curves);
        byte[] picture = await File.ReadAllBytesAsync(image, token).ConfigureAwait(false);
        if (!FaceTrackingArchive.IsPicture(picture))
            throw new InvalidDataException("追踪画面的分辨率或大小无效。");
        return new(1, sourceHash, frame, picture, curves, null, FaceTrackingStyle.Default);
    }
}
