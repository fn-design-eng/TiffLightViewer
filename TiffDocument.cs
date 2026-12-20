using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace TiffLightViewer;

public sealed class TiffDocument : IDisposable
{
    private const int CacheRadius = 1;
    private const int MaxPreviewPixels = 16_000_000;
    private readonly Dictionary<int, TiffPage> _cache = [];
    private readonly object _cacheLock = new();
    private readonly TiffDecoderBackend _backend;
    private readonly string _path;
    private bool _disposed;

    public TiffDocument(string path)
    {
        _path = path;
        try
        {
            PageCount = ReadWpfPageCount(path);
            _backend = TiffDecoderBackend.Wpf;
        }
        catch (Exception wpfException)
        {
            try
            {
                PageCount = ReadMagickPageCount(path);
                _backend = TiffDecoderBackend.Magick;
            }
            catch (Exception magickException)
            {
                throw new NotSupportedException(
                    $"TIFFとして読み込めませんでした。WPF: {wpfException.Message} / Magick.NET: {magickException.Message}",
                    magickException);
            }
        }
    }

    public int PageCount { get; }

    public Task<TiffPage> LoadPageAsync(int pageIndex, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (pageIndex < 0 || pageIndex >= PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(pageIndex, out var cached))
            {
                return Task.FromResult(cached);
            }
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = _backend == TiffDecoderBackend.Magick
                ? LoadMagickPage(pageIndex)
                : LoadWpfPage(pageIndex);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_cacheLock)
            {
                _cache[pageIndex] = page;
                TrimCache(pageIndex);
            }

            _ = Task.Run(() => PreloadNeighbors(pageIndex, cancellationToken), cancellationToken);
            return page;
        }, cancellationToken);
    }

    public Task<BitmapSource> LoadDetailAsync(
        int pageIndex, Int32Rect region, double scale, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_backend == TiffDecoderBackend.Magick)
            {
                using var images = ReadMagickPage(pageIndex);
                using var image = images[0];
                image.ResetPage();
                image.Crop(new MagickGeometry(region.X, region.Y, (uint)region.Width, (uint)region.Height));
                image.ResetPage();
                if (scale < 1)
                {
                    ResizeMagickImage(image, scale);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return CreateMagickBitmap(image);
            }

            using var stream = OpenRead(_path);
            var frame = CreateWpfDecoder(stream).Frames[pageIndex];
            BitmapSource source = new CroppedBitmap(frame, region);
            if (scale < 1)
            {
                source = ScaleWpfBitmap(source, scale);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return CacheWpfBitmap(source);
        }, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_cacheLock)
        {
            _cache.Clear();
        }
    }

    private static FileStream OpenRead(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static int ReadWpfPageCount(string path)
    {
        using var stream = OpenRead(path);
        var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        return decoder.Frames.Count;
    }

    private static int ReadMagickPageCount(string path)
    {
        using var images = new MagickImageCollection();
        using var stream = OpenRead(path);
        images.Ping(stream);
        return images.Count;
    }

    private static TiffBitmapDecoder CreateWpfDecoder(Stream stream) =>
        new(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);

    private TiffPage LoadWpfPage(int pageIndex)
    {
        using var stream = OpenRead(_path);
        var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[pageIndex];
        var originalWidth = frame.PixelWidth;
        var originalHeight = frame.PixelHeight;
        var scale = GetPreviewScale(originalWidth, originalHeight);
        var source = scale < 1 ? ScaleWpfBitmap(frame, scale) : frame;
        source.Freeze();
        return new TiffPage(source, originalWidth, originalHeight);
    }

    private TiffPage LoadMagickPage(int pageIndex)
    {
        using var images = ReadMagickPage(pageIndex);
        using var image = images[0];
        var originalWidth = (int)Math.Min(int.MaxValue, image.Width);
        var originalHeight = (int)Math.Min(int.MaxValue, image.Height);
        var scale = GetPreviewScale(originalWidth, originalHeight);
        if (scale < 1)
        {
            ResizeMagickImage(image, scale);
        }

        return new TiffPage(CreateMagickBitmap(image), originalWidth, originalHeight);
    }

    private MagickImageCollection ReadMagickPage(int pageIndex)
    {
        using var stream = OpenRead(_path);
        return new(stream, new MagickReadSettings { FrameIndex = (uint)pageIndex, FrameCount = 1 });
    }

    private static BitmapSource CreateMagickBitmap(IMagickImage<byte> image)
    {
        var bytes = image.ToByteArray(MagickFormat.Png);
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();

        return bitmap;
    }

    private static BitmapSource CacheWpfBitmap(BitmapSource source)
    {
        var bitmap = new CachedBitmap(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        bitmap.Freeze();
        return bitmap;
    }

    private static double GetPreviewScale(int width, int height) =>
        Math.Min(1, Math.Sqrt(MaxPreviewPixels / (double)((long)width * height)));

    private static BitmapSource ScaleWpfBitmap(BitmapSource source, double scale) =>
        new TransformedBitmap(source, new ScaleTransform(
            Math.Max(scale, 1.0 / source.PixelWidth),
            Math.Max(scale, 1.0 / source.PixelHeight)));

    private static void ResizeMagickImage(IMagickImage<byte> image, double scale)
    {
        var width = Math.Max(1, (uint)Math.Round(image.Width * scale));
        var height = Math.Max(1, (uint)Math.Round(image.Height * scale));
        image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
    }

    private void PreloadNeighbors(int centerPageIndex, CancellationToken cancellationToken)
    {
        for (var pageIndex = centerPageIndex - CacheRadius; pageIndex <= centerPageIndex + CacheRadius; pageIndex++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (pageIndex < 0 || pageIndex >= PageCount || pageIndex == centerPageIndex)
            {
                continue;
            }

            lock (_cacheLock)
            {
                if (_cache.ContainsKey(pageIndex))
                {
                    continue;
                }
            }

            try
            {
                var page = _backend == TiffDecoderBackend.Magick
                    ? LoadMagickPage(pageIndex)
                    : LoadWpfPage(pageIndex);
                lock (_cacheLock)
                {
                    if (_disposed || cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    _cache.TryAdd(pageIndex, page);
                    TrimCache(centerPageIndex);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private void TrimCache(int centerPageIndex)
    {
        var staleKeys = _cache.Keys
            .Where(key => Math.Abs(key - centerPageIndex) > CacheRadius)
            .ToArray();

        foreach (var key in staleKeys)
        {
            _cache.Remove(key);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

internal enum TiffDecoderBackend
{
    Wpf,
    Magick,
}
