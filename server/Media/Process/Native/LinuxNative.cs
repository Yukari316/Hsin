using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Hsin.Media.Process.Native;

internal static class LinuxNative
{
    private const int CURRENT_PROCESS = 0;
    private const int SIGTERM         = 15;
    private const int EPERM           = 1;
    private const int ESRCH           = 3;

    /// <summary>
    /// 将当前进程放入以自身为组长的新进程组，隔离来自调用方前台终端的进程组信号。
    /// 若当前进程已是会话首进程（已独立拥有进程组），则保持现状。
    /// </summary>
    public static void StartNewProcessGroup()
    {
        if (SetProcessGroup(CURRENT_PROCESS, CURRENT_PROCESS) == 0)
            return;

        int error = Marshal.GetLastPInvokeError();
        if (error == EPERM && GetSessionId(CURRENT_PROCESS) == Environment.ProcessId)
            return;

        throw new Win32Exception(error, "Unable to move the Linux MediaMTX guardian into its own process group.");
    }

    /// <summary>
    /// 向指定进程发送 <c>SIGTERM</c>；目标进程已不存在（<c>ESRCH</c>）时返回 <see langword="false"/>。
    /// </summary>
    public static bool TryTerminate(int processId)
    {
        if (Kill(processId, SIGTERM) == 0)
            return true;

        int error = Marshal.GetLastPInvokeError();
        if (error == ESRCH)
            return false;

        throw new Win32Exception(error, "Unable to signal the owned MediaMTX process.");
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int processId, int signal);

    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetProcessGroup(int processId, int processGroupId);

    [DllImport("libc", EntryPoint = "getsid", SetLastError = true)]
    private static extern int GetSessionId(int processId);
}
