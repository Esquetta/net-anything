using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetAnything;

/// <summary>
/// Asks a running worker to stop the way Ctrl+C would, so that it runs its own shutdown. On Windows the signal can
/// only be sent from a process attached to the worker's console; a helper process does that, never the tool itself.
/// </summary>
public static class WorkerSignal
{
    /// <summary>Asks <paramref name="process"/> to stop; false when the request could not be sent.</summary>
    public static bool RequestStop(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Kill(process.Id, SigInt) == 0;
        }

        var helper = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        helper.ArgumentList.Add(typeof(WorkerSignal).Assembly.Location);
        helper.ArgumentList.Add("stop-gently");
        helper.ArgumentList.Add(process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var sender = Process.Start(helper);
        if (sender is null || !sender.WaitForExit(10_000))
        {
            return false;
        }

        return sender.ExitCode == 0;
    }

    /// <summary>Run in the helper process: attaches to the worker's console and sends Ctrl+C to it.</summary>
    public static int SendStop(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Kill(processId, SigInt) == 0 ? 0 : 1;
        }

        FreeConsole();
        if (!AttachConsole((uint)processId))
        {
            return 1;
        }

        // The helper shares the console now; it must not stop itself before the event is sent.
        SetConsoleCtrlHandler(null, true);
        var sent = GenerateConsoleCtrlEvent(CtrlCEvent, 0);
        FreeConsole();
        return sent ? 0 : 1;
    }

    private const int SigInt = 2;
    private const uint CtrlCEvent = 0;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler? handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    private delegate bool ConsoleCtrlHandler(uint ctrlType);
}
