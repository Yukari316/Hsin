using SerilogLogger = Serilog.ILogger;

namespace Hsin.Media.Control;

public sealed class RoomMonitor : IAsyncDisposable
{
    private static readonly TimeSpan                SAMPLE_INTERVAL = TimeSpan.FromSeconds(1);
    private readonly        MediaMtxApiClient       api;
    private readonly        SerilogLogger           logger;
    private readonly        CancellationTokenSource stop      = new();
    private readonly        string                  startupId = Guid.NewGuid().ToString("N");
    private                 CancellationTokenSource? linkedStop;
    private                 Task?                    worker;
    private                 RoomSnapshot            snapshot = new();
    private                 bool                    disposed;

    public RoomMonitor(MediaMtxApiClient api, SerilogLogger logger)
    {
        this.api    = api;
        this.logger = logger;
    }

    public RoomSnapshot Snapshot => Volatile.Read(ref snapshot);

    /// <summary>
    /// 启动后台房间状态轮询；传入的 <paramref name="cancellationToken"/> 触发后会立即停止后续请求。
    /// </summary>
    public void Start(CancellationToken cancellationToken = default)
    {
        if (worker is not null)
            return;

        linkedStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
        CancellationToken token = linkedStop.Token;
        worker = Task.Run(() => PollAsync(token));
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await stop.CancelAsync();
        if (worker is not null) await worker;

        linkedStop?.Dispose();
        stop.Dispose();
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(SAMPLE_INTERVAL);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await SampleAsync(cancellationToken);
                if (!await timer.WaitForNextTickAsync(cancellationToken))
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task SampleAsync(CancellationToken cancellationToken)
    {
        try
        {
            MediaPathSnapshot? path = await api.GetLivePathAsync(cancellationToken);
            RoomSnapshot       next;
            if (path is null || !path.Online)
                next = new RoomSnapshot
                {
                    Status     = "idle",
                    Generation = startupId + ":idle"
                };
            else
                next = new RoomSnapshot
                {
                    Status     = "live",
                    Generation = startupId + ":" + (path.SourceId ?? "unknown")
                };

            Volatile.Write(ref snapshot, next);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            Volatile.Write(
                ref snapshot,
                new RoomSnapshot
                {
                    Status     = "unavailable",
                    Generation = startupId + ":unavailable"
                });
            logger.Warning(exception, "MediaMTX room status could not be read");
        }
    }
}
