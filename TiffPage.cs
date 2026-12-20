using System.Windows.Media.Imaging;

namespace TiffLightViewer;

public sealed record TiffPage(BitmapSource Bitmap, int OriginalPixelWidth, int OriginalPixelHeight)
{
    public double PreviewScale => Math.Min(
        Bitmap.PixelWidth / (double)OriginalPixelWidth,
        Bitmap.PixelHeight / (double)OriginalPixelHeight);
}
