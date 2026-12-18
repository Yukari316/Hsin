using System.Diagnostics;
using System.Globalization;
using Hsin.Media.Process.Native;

namespace Hsin.Tests;

public sealed class ProcessLifetimeTests
{
    private const int    EXIT_TIMEOUT_SECONDS = 10;
    private const int    CHILD_WAIT_SECONDS   = 120;
    private const int    READY_TIMEOUT_SECONDS = 10;
    private const int    STAT_PGRP_INDEX       = 2;
    private const string READY_PREFIX          = "READY:";
    private const string STDIN_PREFIX          = "STDIN:";

    [Fact]
    public async Task ClosingOwnedJobTerminatesChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        string script = Path.Combine(
            Path.GetTempPath(),
            "hsin-process-" + Guid.NewGuid().ToString("N") + ".ps1");
        await File.WriteAllTextAsync(script, $"Start-Sleep -Seconds {CHILD_WAIT_SECONDS}");
        WindowsNative.StartedProcess owned =
            WindowsNative.StartInJob(powershell, script);
        try
        {
            Assert.False(owned.Process.HasExited);
            owned.TerminateJob();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(EXIT_TIMEOUT_SECONDS));
            await owned.Process.WaitForExitAsync(timeout.Token);
            Assert.True(owned.Process.HasExited);
        }
        finally
        {
            owned.Dispose();
            File.Delete(script);
        }
    }

    [Theory]
    [InlineData("INT", 130)]
    [InlineData("TERM", 143)]
    [InlineData("STOP", 143)]
    public async Task LinuxGuardianIsolatesProcessGroupStdinAndStopsChild(string stopMode, int expectedExitCode)
    {
        if (!OperatingSystem.IsLinux())
            return;

        string script = Path.Combine(
            Path.GetTempPath(),
            "hsin-guardian-" + Guid.NewGuid().ToString("N") + ".sh");
        string scriptBody =
            "if read -r line; then\n"
            + $"    echo \"{STDIN_PREFIX}$line\"\n"
            + "    exit 99\n"
            + "fi\n"
            + $"echo \"{READY_PREFIX}$$\"\n"
            + $"exec sleep {CHILD_WAIT_SECONDS}\n";
        await File.WriteAllTextAsync(script, scriptBody);

        ProcessStartInfo start = new("dotnet")
        {
            UseShellExecute        = false,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--media-guardian");
        start.ArgumentList.Add("/bin/sh");
        start.ArgumentList.Add(script);

        using Process guardian = Process.Start(start)
                                 ?? throw new IOException("Linux guardian test process did not start.");
        Task<string>  errors   = guardian.StandardError.ReadToEndAsync();
        Task<string>? output   = null;
        int?          childPid = null;
        try
        {
            using CancellationTokenSource readyTimeout = new(TimeSpan.FromSeconds(READY_TIMEOUT_SECONDS));
            while (childPid is null)
            {
                string? line = await guardian.StandardOutput.ReadLineAsync(readyTimeout.Token);
                Assert.NotNull(line);
                Assert.DoesNotContain(STDIN_PREFIX, line, StringComparison.Ordinal);
                if (line.StartsWith(READY_PREFIX, StringComparison.Ordinal))
                    childPid = int.Parse(line[READY_PREFIX.Length..], CultureInfo.InvariantCulture);
            }

            output = guardian.StandardOutput.ReadToEndAsync();
            int parentPgid   = ReadProcessGroupId(Environment.ProcessId);
            int guardianPgid = ReadProcessGroupId(guardian.Id);
            int childPgid    = ReadProcessGroupId(childPid.Value);
            Assert.Equal(guardian.Id, guardianPgid);
            Assert.Equal(guardian.Id, childPgid);
            Assert.NotEqual(parentPgid, guardianPgid);

            if (stopMode == "STOP")
            {
                await guardian.StandardInput.WriteLineAsync("STOP");
                guardian.StandardInput.Close();
            }
            else
            {
                await SendPosixSignalAsync(guardian.Id, stopMode);
            }

            using CancellationTokenSource exitTimeout = new(TimeSpan.FromSeconds(EXIT_TIMEOUT_SECONDS));
            await guardian.WaitForExitAsync(exitTimeout.Token);
            Assert.Equal(expectedExitCode, guardian.ExitCode);
            Assert.False(Directory.Exists($"/proc/{childPid.Value}"));
        }
        finally
        {
            if (!guardian.HasExited)
            {
                guardian.Kill(true);
                await guardian.WaitForExitAsync();
            }

            if (childPid is { } remainingPid && Directory.Exists($"/proc/{remainingPid}"))
                await SendPosixSignalAsync(remainingPid, "KILL", false);

            if (output is not null)
                await output;
            await errors;
            File.Delete(script);
        }
    }

    private static int ReadProcessGroupId(int processId)
    {
        string stat       = File.ReadAllText($"/proc/{processId}/stat");
        int    closeParen = stat.LastIndexOf(')');
        Assert.True(closeParen >= 0, $"Unexpected /proc/{processId}/stat format: {stat}");
        string[] fields = stat[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return int.Parse(fields[STAT_PGRP_INDEX], CultureInfo.InvariantCulture);
    }

    private static async Task SendPosixSignalAsync(int processId, string signalName, bool requireSuccess = true)
    {
        ProcessStartInfo killStart = new("kill")
        {
            UseShellExecute = false
        };
        killStart.ArgumentList.Add("-s");
        killStart.ArgumentList.Add(signalName);
        killStart.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        using Process kill = Process.Start(killStart) ?? throw new IOException("Unable to invoke kill.");
        await kill.WaitForExitAsync();
        if (requireSuccess)
            Assert.Equal(0, kill.ExitCode);
    }
}
