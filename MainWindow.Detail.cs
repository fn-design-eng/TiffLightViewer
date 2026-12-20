using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TiffLightViewer;

public partial class MainWindow
{
    private readonly DispatcherTimer _detailTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(120),
    };

    private CancellationToken _displayedPageToken;
    private PageDetail? _detail;
    private bool _detailLoading;
    private bool _detailRefreshPending;

    private void ImageScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        UpdatePanCursor();
        UpdateImageScalingMode();
        QueueDetailRefresh();
    }

    private void QueueDetailRefresh()
    {
        _detailTimer.Stop();
        if (_currentPage is not null && !_displayedPageToken.IsCancellationRequested &&
            NeedsDetail(_currentPage))
        {
            _detailTimer.Start();
        }
    }

    private async void DetailTimer_Tick(object? sender, EventArgs e)
    {
        _detailTimer.Stop();
        if (_document is not { } document || _currentPage is not { } page ||
            _displayedPageToken.IsCancellationRequested || GetVisibleRegion(page) is not { } visible)
        {
            return;
        }

        // Reuse detail when a small pan or zoom stays within its bounds and sampling density.
        var scale = Math.Min(1, Math.Pow(2, Math.Ceiling(Math.Log2(_zoom))));
        if (_detail is { } detail && detail.Covers(visible, scale))
        {
            return;
        }

        if (_detailLoading)
        {
            _detailRefreshPending = true;
            return;
        }

        var pageIndex = _pageIndex;
        var token = _displayedPageToken;
        var region = ClampRegion(page, visible, 96 / _zoom);
        _detailLoading = true;
        try
        {
            var pixels = new Int32Rect((int)region.X, (int)region.Y, (int)region.Width, (int)region.Height);
            var bitmap = await document.LoadDetailAsync(pageIndex, pixels, scale, token);
            if (!token.IsCancellationRequested && GetVisibleRegion(page) is { } current &&
                region.Contains(current) && scale >= Math.Min(1, _zoom))
            {
                _detail = new PageDetail(region, scale, ComposeDetail(page, region, bitmap));
                UpdateImageScalingMode();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or COMException or ArgumentException or InvalidOperationException
            || MagickTiffDecoder.IsDependencyFailure(ex))
        {
            if (!token.IsCancellationRequested && NeedsDetail(page))
            {
                SetStatus("詳細画像を読み込めなかったため、プレビューを表示しています。");
            }
        }
        finally
        {
            _detailLoading = false;
            if (_detailRefreshPending)
            {
                _detailRefreshPending = false;
                QueueDetailRefresh();
            }
        }
    }

    private Rect? GetVisibleRegion(TiffPage page)
    {
        if (!NeedsDetail(page) || ViewerImage.ActualWidth <= 0 || ViewerImage.ActualHeight <= 0)
        {
            return null;
        }

        var viewport = new Rect(0, 0, ImageScrollViewer.ViewportWidth, ImageScrollViewer.ViewportHeight);
        var bounds = ImageScrollViewer.TransformToVisual(ViewerImage).TransformBounds(viewport);
        var scaleX = page.OriginalPixelWidth / ViewerImage.ActualWidth;
        var scaleY = page.OriginalPixelHeight / ViewerImage.ActualHeight;
        var visible = new Rect(bounds.X * scaleX, bounds.Y * scaleY, bounds.Width * scaleX, bounds.Height * scaleY);
        visible.Intersect(new Rect(0, 0, page.OriginalPixelWidth, page.OriginalPixelHeight));
        return visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0 ? null : visible;
    }

    private bool NeedsDetail(TiffPage page) => page.PreviewScale < 1 && _zoom > page.PreviewScale;

    private static Rect ClampRegion(TiffPage page, Rect visible, double margin)
    {
        visible.Inflate(margin, margin);
        var left = Math.Max(0, Math.Floor(visible.Left));
        var top = Math.Max(0, Math.Floor(visible.Top));
        var right = Math.Min(page.OriginalPixelWidth, Math.Ceiling(visible.Right));
        var bottom = Math.Min(page.OriginalPixelHeight, Math.Ceiling(visible.Bottom));
        return new Rect(left, top, right - left, bottom - top);
    }

    private static DrawingImage ComposeDetail(TiffPage page, Rect region, BitmapSource bitmap)
    {
        var pageBounds = new Rect(0, 0, page.OriginalPixelWidth, page.OriginalPixelHeight);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            // Preserve the page coordinate space without drawing the preview beside the crop.
            context.DrawRectangle(Brushes.Transparent, null, pageBounds);
            context.DrawImage(bitmap, region);
        }

        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private void UpdateImageScalingMode()
    {
        if (_currentPage is not { } page)
        {
            return;
        }

        // A partial detail image would show a seam while the viewport moves past it.
        var detail = _detail is { } candidate && GetVisibleRegion(page) is { } visible
            && candidate.Region.Contains(visible) ? candidate : null;
        ImageSource source = detail is null ? page.Bitmap : detail.Image;
        if (ViewerImage.Source != source)
        {
            ViewerImage.Source = source;
        }

        var isNativeScale = _zoom >= 1 && (page.PreviewScale == 1 || detail?.Scale == 1);
        var mode = isNativeScale ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality;
        if (RenderOptions.GetBitmapScalingMode(ViewerImage) != mode)
        {
            RenderOptions.SetBitmapScalingMode(ViewerImage, mode);
        }
    }

    private sealed record PageDetail(Rect Region, double Scale, DrawingImage Image)
    {
        public bool Covers(Rect visible, double scale) => Scale >= scale && Region.Contains(visible);
    }
}
