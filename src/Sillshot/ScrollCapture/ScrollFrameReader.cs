using System.Collections.Concurrent;
using Sillshot.Core.ScrollCapture;

namespace Sillshot.ScrollCapture;

// A single dispatcher-side producer awaits each request. GDI handles and the
// borrowed DIB span stay on one OS thread for their entire lifetime.
internal sealed class ScrollFrameReader(int x,int y,int width,int height) : IDisposable
{
    public int ScreenX => x;
    public int ScreenY => y;
    public int Width => width;
    public int Height => height;

    private sealed record Request(byte[]? Previous,byte[]? Reuse,bool Exact,TaskCompletionSource<byte[]?> Reply);
    private readonly BlockingCollection<Request> _requests = new(1);
    private bool _started, _closed;

    public Task<byte[]?> ReadAsync(byte[]? previous = null,byte[]? reuse = null,bool exact = false)
    {
        ObjectDisposedException.ThrowIf(_closed,this);
        if (!_started)
        {
            new Thread(Run) { IsBackground = true, Name = "Sillshot.ScrollCapture" }.Start();
            _started = true;
        }
        var reply = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_requests.TryAdd(new(previous,reuse,exact,reply)))
            throw new InvalidOperationException("抓帧请求重复");
        return reply.Task;
    }

    private void Run()
    {
        FrameGrabber? grabber = null;
        try
        {
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                try
                {
                    grabber ??= new FrameGrabber(x,y,width,height);
                    request.Reply.SetResult(Capture(grabber,request));
                }
                catch (Exception ex) { request.Reply.SetException(ex); }
            }
        }
        finally
        {
            grabber?.Dispose();
            _requests.Dispose();
        }
    }

    private static byte[]? Capture(FrameGrabber grabber,Request request)
    {
        var pixels = grabber.Grab();
        if (request.Previous is { } old &&
            (request.Exact ? pixels.SequenceEqual(old) : ScrollEngine.IsStill(pixels,old))) return null;
        var frame = request.Reuse ?? GC.AllocateUninitializedArray<byte>(pixels.Length);
        pixels.CopyTo(frame);
        return frame;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        // Don't block the dispatcher on a GPU readback. The worker releases
        // the DC after its last request; the runner ignores stale completions.
        if (_started) _requests.CompleteAdding();
        else _requests.Dispose();
    }
}
