using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
                PageCount = MagickTiffDecoder.ReadPageCount(path);
                _backend = TiffDecoderBackend.Magick;
            }
            catch (Exception ex) when ((wpfException is NotSupportedException or FileFormatException)
                && MagickTiffDecoder.IsDependencyFailure(ex)
                && DataClasysFileService.LooksLikePlainTiff(path))
            {
                throw new InvalidOperationException(
                    "このTIFFの表示には追加デコーダーが必要です。付属の Install-TiffDecoder.ps1 を実行してください。",
                    ex);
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
                ? MagickTiffDecoder.LoadPreview(_path, pageIndex)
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
                return MagickTiffDecoder.LoadDetail(_path, pageIndex, region, scale, cancellationToken);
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

    internal static FileStream OpenRead(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static int ReadWpfPageCount(string path)
    {
        using var stream = OpenRead(path);
        var decoder = new TiffBitmapDecoder(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        return decoder.Frames.Count;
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
        if (scale < 1)
        {
            // Materialize the preview before the detail layer uses it on the UI dispatcher.
            var preview = CacheWpfBitmap(ScaleWpfBitmap(frame, scale));
            return new TiffPage(preview, originalWidth, originalHeight);
        }

        frame.Freeze();
        return new TiffPage(frame, originalWidth, originalHeight);
    }

    private static BitmapSource CacheWpfBitmap(BitmapSource source)
    {
        var bitmap = new CachedBitmap(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        bitmap.Freeze();
        return bitmap;
    }

    internal static double GetPreviewScale(int width, int height) =>
        Math.Min(1, Math.Sqrt(MaxPreviewPixels / (double)((long)width * height)));

    private static BitmapSource ScaleWpfBitmap(BitmapSource source, double scale) =>
        new TransformedBitmap(source, new ScaleTransform(
            Math.Max(scale, 1.0 / source.PixelWidth),
            Math.Max(scale, 1.0 / source.PixelHeight)));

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
                    ? MagickTiffDecoder.LoadPreview(_path, pageIndex)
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
