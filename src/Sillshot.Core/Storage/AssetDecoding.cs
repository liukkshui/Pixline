using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace Sillshot.Core.Storage;

public sealed partial class ImageAssetHandle
{
    public Task<BitmapSource?> GetFullImageAsync(CancellationToken token = default) =>
        _manager.DecodeAsync((Id, "original"), () => GetFullImage(), token);

    public Task<BitmapSource?> GetThumbnailAsync(int width, int height, PegCrop crop, string category,
        CancellationToken token = default) =>
        _manager.DecodeAsync(MediaAssetManager.ThumbnailRequestKey(Id, width, height, crop, category),
            () => GetThumbnail(width, height, crop, category), token);

    public Task<BitmapSource?> GetPanPreviewAsync(PegCrop crop, CancellationToken token) =>
        _manager.DecodeAsync((Id, "pan", crop), () => GetPanPreview(crop), token);

    public Task<BitmapSource?> GetSegmentAsync(bool vertical, int index, int count, CancellationToken token) =>
        _manager.DecodeAsync((Id, "tile", vertical, index, count),
            () => _manager.GetSegment(this, vertical, index, count), token);
}

public sealed partial class MediaAssetManager
{
    private sealed class Request
    {
        public readonly CancellationTokenSource Stop = new();
        public required Task<BitmapSource?> Work;
        public int Waiters;
    }
    private readonly SemaphoreSlim _decodeSlots = new(2);
    private readonly Dictionary<object, Request> _requests = new();

    // Cancellation detaches one view; only the last waiter cancels queued work.
    internal async Task<BitmapSource?> DecodeAsync(object key, Func<BitmapSource?> load, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request request;
        lock (_requests)
        {
            if (!_requests.TryGetValue(key, out request!))
            {
                request = new Request { Work = null! };
                request.Work = RunAsync(request.Stop.Token);
                _requests.Add(key, request);
            }
            request.Waiters++;
        }
        try { return await request.Work.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (_requests)
            {
                if (--request.Waiters == 0)
                {
                    _requests.Remove(key);
                    request.Stop.Cancel();
                    request.Stop.Dispose();
                }
            }
        }

        async Task<BitmapSource?> RunAsync(CancellationToken cancellation)
        {
            await _decodeSlots.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    lock (_gate) if (_disposed) return null;
                    return load();
                }, cancellation).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceWarning("Image decode: {0}", ex.Message);
                return null;
            }
            finally { _decodeSlots.Release(); }
        }
    }

    internal BitmapSource? GetSegment(ImageAssetHandle asset, bool vertical, int index, int count)
    {
        if (count < 2 || index < 0 || index >= count) return null;
        var w = asset.PixelWidth;
        var h = asset.PixelHeight;
        var length = vertical ? h : w;
        if (count > length) return null;
        var key = new ThumbKey(asset.Id, vertical ? "segment-v" : "segment-h", index, count);
        if (_thumbCache.TryGet(key, out var cached)) return cached;
        // Half a tile on either side keeps a whole viewport available across seams.
        int first = (int)Math.Max(0, (index - .5) * length / count);
        int last = (int)Math.Min(length, Math.Ceiling((index + 1.5) * length / count));
        var rect = vertical ? new Int32Rect(0,first,w,last-first) : new Int32Rect(first,0,last-first,h);
        using var lease = asset.AcquireUsageLock();
        BitmapSource? tile;
        if (_fullCache.TryGet(asset.Id, out var full) && full != null)
        {
            tile = CreateThumbnailFromSource(new CroppedBitmap(full,rect),
                vertical ? PanLongWidth : PanMaxLongSide, vertical ? PanMaxLongSide : PanWideHeight, PegCrop.None);
        }
        else if (asset.DiskPath is { } path)
        {
            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.SourceRect = rect;
            if (vertical) image.DecodePixelWidth = Math.Min(w, PanLongWidth);
            else image.DecodePixelHeight = Math.Min(h, PanWideHeight);
            image.EndInit();
            image.Freeze();
            tile = CopyIndependentFrozen(image);
        }
        else return null;
        if (tile != null) lock (_gate) if (_records.ContainsKey(asset.Id))
            _thumbCache.Put(key, tile, EstimateBitmapBytes(tile), "pan");
        return tile;
    }
}
