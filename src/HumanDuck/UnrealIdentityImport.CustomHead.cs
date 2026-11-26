using System.Diagnostics;
using System.Numerics;

namespace HumanDuck;

internal static partial class UnrealIdentityImport
{
    internal static async Task SolveCustomHeadAsync(string editor, string donor, Scene source, FaceTrackingArchive tracking,
        string destination, CancellationToken token, IProgress<ImportProgress> progress)
    {
        var host = PrepareHost(editor, token);
        try
        {
            string saved = Directory.CreateDirectory(Path.Combine(host.FullName, "Saved")).FullName;
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                File.Copy(donor, Path.Combine(saved, "donor.dna"));
                WriteCustomHeadTarget(Path.Combine(saved, "target.bin"), source, tracking.Frame, token);
                File.WriteAllBytes(Path.Combine(saved, "reference.png"), tracking.Picture);
            }, token).ConfigureAwait(false);

            string log = Path.Combine(host.FullName, "HeadSolve.log");
            var start = new ProcessStartInfo(editor) { WorkingDirectory = host.FullName, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { Path.Combine(host.FullName, ProjectFile), "-run=HumanDuckCustomHead", "-abslog=" + log,
                "-unattended", "-nullrhi", "-nop4", "-nosplash", "-nosound", "-NoTraceServer", "-NoTelemetry", "-NoAnalytics",
                "-NoMessageBus", "-NoCrashDialog", "-NoShaderCompile", "-DDC=NoShared", "-DDC-ForceMemoryCache",
                "-NoZenAutoLaunch", "-NoEpicPortal", "-ini:Engine:[HTTP]:bEnableHttp=false" })
                start.ArgumentList.Add(arg);
            progress.Report(new(67, "MetaHuman Creator 正在求解头模并生成表情绑定…"));
            int exitCode = await RunEditorAsync(start, token).ConfigureAwait(false);
            string output = Path.Combine(saved, "solved.dna");
            if (exitCode != 0 || new FileInfo(output) is not { Exists: true, Length: > 0 and <= 268435456 })
            {
                var failure = new FileInfo(Path.Combine(saved, "solve-error.txt"));
                string? reason = failure is { Exists: true, Length: > 0 and < 4096 }
                    ? await File.ReadAllTextAsync(failure.FullName, token).ConfigureAwait(false) : LastLogError(log);
                throw new InvalidDataException("MetaHuman 头部求解失败 · " + (reason?.Trim() ?? $"UE 退出码 {exitCode}"));
            }
            token.ThrowIfCancellationRequested();
            File.Copy(output, destination, overwrite: true);
        }
        finally { DeleteHost(host); }
    }

    private static void WriteCustomHeadTarget(string path, Scene source, FaceTrackingFrame frame, CancellationToken token)
    {
        using var writer = new BinaryWriter(new BufferedStream(File.Create(path)));
        writer.Write(1);
        writer.Write(source.Vertices.Length);
        writer.Write(source.Indices.Length);
        WriteUePoint(frame.Camera.Eye);
        WriteUePoint(frame.Target);
        writer.Write(frame.HorizontalFov);
        for (int i = 0; i < source.Vertices.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            WriteUePoint(source.Vertices[i].Position);
        }
        for (int i = 0; i < source.Indices.Length; i += 3)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            writer.Write(source.Indices[i]);
            writer.Write(source.Indices[i + 2]);
            writer.Write(source.Indices[i + 1]);
        }
        void WriteUePoint(Vector3 p)
        {
            writer.Write(-100 * p.X);
            writer.Write(100 * p.Z);
            writer.Write(100 * p.Y);
        }
    }
}
