using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace TiffLightViewer;

public partial class MainWindow
{
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _pendingLoad;
    private bool _closed;
    private bool _opening;
    private bool _plainSourceChanged;
    private bool _changedWhileOpening;

    private void Watch(string path)
    {
        _watcher?.Dispose();
        _watcher = null;
        try
        {
            _watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            _watcher.Changed += SourceChanged;
            _watcher.Created += SourceChanged;
            _watcher.Deleted += SourceChanged;
            _watcher.Renamed += SourceChanged;
            _watcher.Error += SourceChanged;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void SourceChanged(object sender, EventArgs e)
    {
        // Process queued changes before normal-priority decode continuations.
        Dispatcher.InvokeAsync(() =>
        {
            if (_closed || sender != _watcher)
                return;

            if (e is ErrorEventArgs && _watcher is { } watcher)
                Watch(Path.Combine(watcher.Path, watcher.Filter));

            if (_opening)
                _changedWhileOpening = true;
            else if (_currentFile is { } current)
                _ = ReloadAsync(current);
        }, DispatcherPriority.Send);
    }

    private async Task OpenPathAsync(string path)
    {
        if (_closed)
            return;

        _pendingLoad?.Cancel();
        using var request = _pendingLoad = new CancellationTokenSource();
        _opening = true;
        _changedWhileOpening = false;
        IsEnabled = false;
        try
        {
            if (!DataClasysFileService.IsTiffExtension(path))
                throw new InvalidOperationException("TIFFファイルを選択してください。");

            path = Path.GetFullPath(path);
            Watch(path);
            SetStatus("読み込み中...");
            do
            {
                _changedWhileOpening = false;
                await LoadDocumentAsync(path, null, request.Token);
                request.Token.ThrowIfCancellationRequested();
            } while (_changedWhileOpening);

            Title = $"{Path.GetFileName(path)} - Tiff Light Viewer";
            TitleText.Text = path;
            EmptyText.Visibility = Visibility.Collapsed;
            RefreshFolderList(path);
        }
        catch (Exception) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (_currentFile is { } previous)
                Watch(previous.OriginalPath);
            else
            {
                _watcher?.Dispose();
                _watcher = null;
            }
            SetStatus("読み込みに失敗しました");
            MessageBox.Show(this, ex.Message, "読み込みエラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!_closed && request == _pendingLoad)
            {
                _pendingLoad = null;
                _opening = false;
                IsEnabled = true;
                Focus();
            }
        }
    }

    private async Task ReloadAsync(PreparedTiffFile current)
    {
        _pendingLoad?.Cancel();
        using var request = _pendingLoad = new CancellationTokenSource();
        var token = request.Token;
        // Do not overlay details from a changing source onto the previous preview.
        if (!current.IsDecrypted)
        {
            _plainSourceChanged = true;
            _pageLoadCts?.Cancel();
        }
        try
        {
            foreach (var delay in new[] { 300, 500, 1000, 2000, 4000 })
            {
                await Task.Delay(delay, token);
                token.ThrowIfCancellationRequested();
                try
                {
                    await LoadDocumentAsync(current.OriginalPath, current, token);
                    return;
                }
                catch (InvalidOperationException) when (current.IsDecrypted && !token.IsCancellationRequested)
                {
                    // Do not repeatedly invoke CLSUClient after a rejected request.
                    break;
                }
                catch (TimeoutException) when (!token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // An editor can truncate or temporarily remove the destination.
                }
            }
            _pageIndex = _displayedPageIndex;
            SetStatus("更新を読み込めませんでした。直前の画像を表示しています。");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (request == _pendingLoad)
                _pendingLoad = null;
        }
    }

    private async Task LoadDocumentAsync(string path, PreparedTiffFile? previous, CancellationToken token)
    {
        var prepared = new PreparedTiffFile(path, path, false, "平文TIFF");
        TiffDocument? candidate = null;
        try
        {
            try
            {
                candidate = await Task.Run(() => new TiffDocument(path), token);
            }
            catch (NotSupportedException) when (previous?.IsDecrypted != false)
            {
                token.ThrowIfCancellationRequested();
                if (previous is null)
                    SetStatus("DataClasys復号を試行中...");
                Action<string>? progress = previous is null
                    ? message => Dispatcher.InvokeAsync(() =>
                    {
                        if (_opening && !token.IsCancellationRequested && _pendingLoad?.Token == token)
                            SetStatus(message);
                    })
                    : null;
                prepared = await Task.Run(() => _fileService.PrepareAsync(path,
                    skipPlainTiffProbe: true, progressCallback: progress, cancellationToken: token), token);
            }

            // CLSUClient may exit before the page data has finished writing. Reuse this
            // workspace while waiting, never the prepared file of the previous generation.
            var wait = Stopwatch.StartNew();
            int index;
            TiffPage page;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    candidate ??= await Task.Run(() => new TiffDocument(prepared.DisplayPath), token);
                    if (candidate.PageCount == 0)
                        throw new InvalidOperationException("表示できるページがありません。");

                    int RequestedIndex() => previous is null ? 0 : Math.Min(_pageIndex, candidate.PageCount - 1);
                    do
                    {
                        index = RequestedIndex();
                        page = await candidate.LoadPageAsync(index, token);
                        token.ThrowIfCancellationRequested();
                    } while (index != RequestedIndex());
                    break;
                }
                catch (Exception ex) when (prepared.IsDecrypted && !token.IsCancellationRequested)
                {
                    if (wait.Elapsed >= TimeSpan.FromMinutes(2))
                        throw new TimeoutException("復号後のページを読み込めませんでした。", ex);

                    candidate?.Dispose();
                    candidate = null;
                    await Task.Delay(500, token);
                }
            }

            if (_changedWhileOpening && previous is null)
                return;

            var horizontal = ImageScrollViewer.HorizontalOffset;
            var vertical = ImageScrollViewer.VerticalOffset;
            _pageLoadCts?.Cancel();
            _pageLoadCts?.Dispose();
            _pageLoadCts = new CancellationTokenSource();
            _document?.Dispose();
            _fileService.Release(_currentFile);
            _document = candidate;
            _currentFile = prepared;
            _plainSourceChanged = false;
            candidate = null;
            _pageIndex = index;
            if (previous is null)
            {
                _rotation = 0;
                _fitToWindow = true;
                ImageRotateTransform.Angle = 0;
            }
            DisplayPage(page, _pageLoadCts.Token);
            if (previous is not null && !_fitToWindow)
                ScrollToClampedOffset(horizontal, vertical);
        }
        finally
        {
            candidate?.Dispose();
            if (prepared != _currentFile)
                _fileService.Release(prepared);
        }
    }
}
