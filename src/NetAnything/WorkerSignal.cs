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
        // A process that already ended has nothing to stop, and its number may belong to another process by now.
        if (process.HasExited)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            // SIGTERM, which the Generic Host stops gently on and dotnet run passes on to the program it started.
            return Kill(process.Id, SigTerm) == 0;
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
            return Kill(processId, SigTerm) == 0 ? 0 : 1;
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

    private const int SigTerm = 15;
    private const uint CtrlCEvent = 0;

    /// <summary>
    /// On Windows, a process started by something that ignores Ctrl+C (CREATE_NEW_PROCESS_GROUP) ignores it too, and
    /// passes that on to the worker it starts, which then could not be asked to stop. Turns Ctrl+C handling back on.
    /// </summary>
    public static void AllowCtrlC()
    {
        if (OperatingSystem.IsWindows())
        {
            SetConsoleCtrlHandler(null, false);
        }
    }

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
