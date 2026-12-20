using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace TiffLightViewer;

internal static class MagickTiffDecoder
{
    // Keep Magick types out of methods that must run when the optional decoder is absent.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ReadPageCount(string path)
    {
        try
        {
            using var stream = TiffDocument.OpenRead(path);
            using var images = new MagickImageCollection();
            images.Ping(stream);
            return images.Count;
        }
        catch (MagickException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static TiffPage LoadPreview(string path, int pageIndex)
    {
        try
        {
            using var images = ReadPage(path, pageIndex);
            using var image = images[0];
            var width = (int)Math.Min(int.MaxValue, image.Width);
            var height = (int)Math.Min(int.MaxValue, image.Height);
            var scale = TiffDocument.GetPreviewScale(width, height);
            if (scale < 1)
            {
                Resize(image, scale);
            }

            return new TiffPage(CreateBitmap(image), width, height);
        }
        catch (MagickException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static BitmapSource LoadDetail(
        string path, int pageIndex, Int32Rect region, double scale, CancellationToken cancellationToken)
    {
        try
        {
            using var images = ReadPage(path, pageIndex);
            using var image = images[0];
            image.ResetPage();
            image.Crop(new MagickGeometry(region.X, region.Y, (uint)region.Width, (uint)region.Height));
            image.ResetPage();
            if (scale < 1)
            {
                Resize(image, scale);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return CreateBitmap(image);
        }
        catch (MagickException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    public static bool IsDependencyFailure(Exception exception)
    {
        while (exception is TypeInitializationException { InnerException: { } inner })
        {
            exception = inner;
        }

        return exception is FileNotFoundException or FileLoadException or BadImageFormatException
            or DllNotFoundException or EntryPointNotFoundException;
    }

    private static MagickImageCollection ReadPage(string path, int pageIndex)
    {
        using var stream = TiffDocument.OpenRead(path);
        return new(stream, new MagickReadSettings { FrameIndex = (uint)pageIndex, FrameCount = 1 });
    }

    private static BitmapSource CreateBitmap(IMagickImage<byte> image)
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

    private static void Resize(IMagickImage<byte> image, double scale)
    {
        var width = Math.Max(1, (uint)Math.Round(image.Width * scale));
        var height = Math.Max(1, (uint)Math.Round(image.Height * scale));
        image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
    }
}
