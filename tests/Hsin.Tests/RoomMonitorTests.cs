using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Hsin.Configuration;
using Hsin.Media.Control;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Hsin.Tests;

public sealed class RoomMonitorTests
{
    private const int CONNECT_TIMEOUT_SECONDS = 5;
    private const int STOP_TIMEOUT_SECONDS    = 2;

    [Fact]
    public async Task PreCancelledShutdownTokenSkipsPollingWithoutWarning()
    {
        int closedPort = ReserveClosedPort();
        await RunWithMonitorAsync(
            closedPort,
            async (monitor, sink) =>
            {
                using CancellationTokenSource shutdown = new();
                await shutdown.CancelAsync();
                monitor.Start(shutdown.Token);
                await monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(STOP_TIMEOUT_SECONDS));

                Assert.DoesNotContain(sink.Events, entry => entry.Level >= LogEventLevel.Warning);
                Assert.Equal("initializing", monitor.Snapshot.Status);
            });
    }

    [Fact]
    public async Task CancellingShutdownTokenAbortsInFlightPollWithoutWarning()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await RunWithMonitorAsync(
            port,
            async (monitor, sink) =>
            {
                using CancellationTokenSource connectTimeout = new(TimeSpan.FromSeconds(CONNECT_TIMEOUT_SECONDS));
                Task<TcpClient>               accepted       = listener.AcceptTcpClientAsync(connectTimeout.Token).AsTask();
                using CancellationTokenSource shutdown       = new();
                monitor.Start(shutdown.Token);

                using TcpClient serverSide = await accepted;
                await shutdown.CancelAsync();
                await monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(STOP_TIMEOUT_SECONDS));

                Assert.DoesNotContain(sink.Events, entry => entry.Level >= LogEventLevel.Warning);
                Assert.Equal("initializing", monitor.Snapshot.Status);
            });
    }

    private static int ReserveClosedPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task RunWithMonitorAsync(
        int                                      controlPort,
        Func<RoomMonitor, CollectingSink, Task>  assertion)
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "hsin-room-monitor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string configPath = Path.Combine(directory, "hsin.json");
            HsinOptions options = new()
            {
                Publish = new PublishOptions
                {
                    BearerToken = "publisher:test-secret"
                },
                Logging = new LoggingOptions
                {
                    FileEnabled = false
                },
                MediaMtx = new MediaMtxOptions
                {
                    ControlApi = new ControlApiOptions
                    {
                        Port = controlPort
                    }
                }
            };
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(options));
            using ResolvedConfiguration configuration = await ConfigurationLoader.LoadAsync(configPath);
            using MediaMtxApiClient     api           = new(configuration);
            CollectingSink              sink          = new();
            using Logger                logger        = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            await using RoomMonitor     monitor       = new(api, logger);
            await assertion(monitor, sink);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            Events.Enqueue(logEvent);
        }
    }
}
