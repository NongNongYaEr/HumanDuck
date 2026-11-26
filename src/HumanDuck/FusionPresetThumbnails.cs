using System.Numerics;

namespace HumanDuck;

internal sealed record FusionPresetImages(byte[] Head, byte[] Body);

internal sealed class FusionPresetThumbnails(CharacterLibrary library, Func<string> createScratch)
{
    private static readonly Size ThumbnailSize = new(320, 320);
    private readonly SemaphoreSlim renderGate = new(1, 1);

    internal Task<FusionPresetImages> LoadAsync(LibraryCharacter entry, CancellationToken token) =>
        LoadAsync(entry, progress => library.Read(entry.Id, createScratch, token, progress), token, diskCache: true);

    internal Task<FusionPresetImages> LoadAsync(FusionBaseSnapshot snapshot, CancellationToken token) =>
        LoadAsync(snapshot.Entry, progress => library.ReadFusionBase(snapshot, createScratch, token, progress), token, diskCache: false);

    private async Task<FusionPresetImages> LoadAsync(LibraryCharacter entry,
        Func<IProgress<ImportProgress>, OpenedLibraryCharacter> read, CancellationToken token, bool diskCache)
    {
        await renderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var key = Path.Combine(library.PresetPreviewCache, $"{entry.Id:N}-{entry.Revision:N}");
                if (diskCache && ReadCache(key) is { } cached)
                    return cached;
                var images = Render(entry, read, token);
                if (diskCache)
                    WriteCache(key, images);
                return images;
            }, token).ConfigureAwait(false);
        }
        finally { renderGate.Release(); }
    }

    private static FusionPresetImages? ReadCache(string key)
    {
        try { return new(Read(key + "-head.png"), Read(key + "-body.png")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return null;
        }

        static byte[] Read(string path)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 24 or > 2 * 1024 * 1024)
                throw new InvalidDataException("预览缓存大小无效。");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            if (image.Size != ThumbnailSize)
                throw new InvalidDataException("预览缓存尺寸无效。");
            return bytes;
        }
    }

    private static void WriteCache(string key, FusionPresetImages images)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(key)!);
            Write(key + "-head.png", images.Head);
            Write(key + "-body.png", images.Body);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        static void Write(string path, byte[] bytes)
        {
            string temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true);
            }
            finally { DnaDocument.DeleteScratch(temporary); }
        }
    }

    private FusionPresetImages Render(LibraryCharacter entry,
        Func<IProgress<ImportProgress>, OpenedLibraryCharacter> read, CancellationToken token)
    {
        using var opened = read(new Progress<ImportProgress>());
        if (opened.Entry.Revision != entry.Revision)
            throw new IOException("人物库记录已更新，请刷新预设列表。");
        token.ThrowIfCancellationRequested();
        var head = opened.Head.EvaluateNeutralWithoutWardrobe();
        token.ThrowIfCancellationRequested();
        var body = opened.Character.Assemble(head);
        token.ThrowIfCancellationRequested();

        // DXGI needs an HWND. Create, render and destroy it on this same background thread.
        using var window = new ThumbnailWindow();
        using var viewport = new NativeViewport(window.Handle);
        var headCamera = PortraitCamera(head);
        var bodyCamera = Camera.FrameFront(body.Minimum, body.Maximum, ThumbnailSize);
        var headPng = Capture(viewport, head, headCamera, createScratch, token);
        var bodyPng = Capture(viewport, body, bodyCamera, createScratch, token);
        token.ThrowIfCancellationRequested();
        return new(headPng, bodyPng);
    }

    private static Camera PortraitCamera(Scene head)
    {
        var fit = Camera.Fit(head, ThumbnailSize);
        return fit with { Target = fit.Target + Vector3.UnitY * ((head.Maximum.Y - head.Minimum.Y) * .15f),
            Distance = fit.Distance * .72f, Yaw = .19f };
    }

    internal static byte[] SkinCover(Scene scene, bool body, Func<string> scratch, CancellationToken token)
    {
        using var window = new ThumbnailWindow();
        using var viewport = new NativeViewport(window.Handle);
        var camera = body ? Camera.FrameFront(scene.Minimum, scene.Maximum, ThumbnailSize) : PortraitCamera(scene);
        using var input = new MemoryStream(Capture(viewport, scene, camera, scratch, token));
        using var portrait = new Bitmap(input);
        return MakeCover(portrait, body ? new Rectangle(153, 79, 26, 42) : new Rectangle(172, 157, 26, 42));
    }

    internal static byte[] SwatchCover(MaterialTexture map)
    {
        using var stream = new MemoryStream(map.Encoded);
        using var source = new Bitmap(stream);
        return MakeCover(source, new Rectangle(source.Width / 2, source.Height / 2, Math.Max(1, source.Width / 8), Math.Max(1, source.Height / 8)));
    }

    private static byte[] MakeCover(Bitmap portrait, Rectangle detail)
    {
        using var cover = new Bitmap(144, 88);
        using (var g = Graphics.FromImage(cover))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(portrait, new Rectangle(0, 0, 88, 88));
            g.DrawImage(portrait, new Rectangle(90, 0, 54, 88), detail, GraphicsUnit.Pixel);
        }
        using var output = new MemoryStream();
        cover.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        return output.ToArray();
    }

    private static byte[] Capture(NativeViewport viewport, Scene scene, Camera camera, Func<string> createScratch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        viewport.Upload(MouthRendering.Apply(scene, scene.Appearance));
        if (viewport.Draw(ThumbnailSize, camera, capture: true) < 100)
            throw new InvalidOperationException("人物预设未生成有效的缩略图。");
        token.ThrowIfCancellationRequested();
        string path = createScratch();
        try
        {
            viewport.SaveLastFrame(ThumbnailSize, path);
            return File.ReadAllBytes(path);
        }
        finally { DnaDocument.DeleteScratch(path); }
    }

    private sealed class ThumbnailWindow : NativeWindow, IDisposable
    {
        internal ThumbnailWindow() => CreateHandle(new CreateParams
        {
            Width = ThumbnailSize.Width,
            Height = ThumbnailSize.Height
        });

        public void Dispose() => DestroyHandle();
    }
}
