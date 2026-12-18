using System.ComponentModel;
using System.Runtime.InteropServices;
using Hsin.Media.Process.Native;
using Serilog;
using Serilog.Core;
using SystemProcess = System.Diagnostics.Process;
using SerilogLogger = Serilog.ILogger;

namespace Hsin.Media.Process;

internal static class LinuxMtxGuardian
{
    private const int MEDIA_STOP_TIMEOUT_SECONDS = 5;
    private const int SIGNAL_EXIT_CODE_OFFSET    = 128;
    private const int SIGINT_NUMBER              = 2;
    private const int SIGTERM_NUMBER             = 15;

    public static async Task<int> RunAsync(string executable, string configurationPath)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("LinuxMtxGuardian is available only on Linux.");

        await using Logger logger = new LoggerConfiguration()
                                    .WriteTo.Console(outputTemplate: "{Message:lj}{NewLine}{Exception}")
                                    .CreateLogger();

        TaskCompletionSource<PosixSignal> signalReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // 在启动媒体子进程前拦截 SIGINT/SIGTERM 并脱离主进程组：
        // 避免 guardian 被信号直接终止而跳过子进程清理，同时防止终端 Ctrl+C 广播直接打断 MediaMTX。
        using PosixSignalRegistration sigInt  = RegisterSignal(PosixSignal.SIGINT, signalReceived);
        using PosixSignalRegistration sigTerm = RegisterSignal(PosixSignal.SIGTERM, signalReceived);
        LinuxNative.StartNewProcessGroup();
        if (signalReceived.Task.IsCompleted)
            return GetSignalExitCode(await signalReceived.Task);

        SystemProcess media = ProcessUtils.Start(
            executable,
            [configurationPath],
            Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
            true,
            true,
            true);
        // 隔离并立即关闭媒体子进程的 stdin，避免其继承或竞争读取 guardian 的控制管道。
        media.StandardInput.Close();
        Task output = ProcessUtils.PumpAsync(
            media.StandardOutput,
            logger.ForContext("Component", "MediaMTX"),
            false);
        Task error = ProcessUtils.PumpAsync(
            media.StandardError,
            logger.ForContext("Component", "MediaMTX"),
            true);

        try
        {
            Task<string?> parentInput = Task.Run(Console.In.ReadLine);
            Task          mediaExit   = media.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAny(parentInput, mediaExit, signalReceived.Task);
            if (media.HasExited)
                return media.ExitCode;

            if (parentInput.IsCompleted)
            {
                string? command = await parentInput;
                if (command is not (null or "STOP"))
                    throw new InvalidDataException("Unexpected LinuxMtxGuardian control message.");

                logger.Information(
                    "Guardian stopping owned MediaMTX process {MediaProcessId}",
                    media.Id);
                await StopMediaAsync(media, logger);
                return media.ExitCode;
            }

            PosixSignal signal = await signalReceived.Task;
            logger.Information(
                "Guardian received {Signal}; stopping owned MediaMTX process {MediaProcessId}",
                signal,
                media.Id);
            await StopMediaAsync(media, logger);
            return GetSignalExitCode(signal);
        }
        finally
        {
            if (!media.HasExited)
                await ProcessUtils.StopProcessTreeAsync(
                    media,
                    TimeSpan.FromSeconds(MEDIA_STOP_TIMEOUT_SECONDS),
                    CancellationToken.None);
            await Task.WhenAll(output, error);
            media.Dispose();
        }
    }

    private static PosixSignalRegistration RegisterSignal(
        PosixSignal                       signal,
        TaskCompletionSource<PosixSignal> signalReceived)
    {
        return PosixSignalRegistration.Create(
            signal,
            context =>
            {
                context.Cancel = true;
                signalReceived.TrySetResult(context.Signal);
            });
    }

    private static async Task StopMediaAsync(SystemProcess media, SerilogLogger logger)
    {
        if (!media.HasExited)
            try
            {
                LinuxNative.TryTerminate(media.Id);
            }
            catch (Win32Exception exception)
            {
                logger.Warning(exception, "Unable to signal owned MediaMTX process {MediaProcessId}", media.Id);
            }

        try
        {
            await ProcessUtils.WaitForExitAsync(
                media,
                TimeSpan.FromSeconds(MEDIA_STOP_TIMEOUT_SECONDS),
                CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            logger.Warning("MediaMTX process {MediaProcessId} did not stop in time", media.Id);
            await ProcessUtils.StopProcessTreeAsync(
                media,
                TimeSpan.FromSeconds(MEDIA_STOP_TIMEOUT_SECONDS),
                CancellationToken.None);
        }
    }

    private static int GetSignalExitCode(PosixSignal signal)
    {
        return signal switch
        {
            PosixSignal.SIGINT  => SIGNAL_EXIT_CODE_OFFSET + SIGINT_NUMBER,
            PosixSignal.SIGTERM => SIGNAL_EXIT_CODE_OFFSET + SIGTERM_NUMBER,
            _                   => SIGNAL_EXIT_CODE_OFFSET
        };
    }
}
