using System.Runtime.InteropServices;
using System.Text;

namespace NetAnything.UiHost;

/// <summary>
/// Starts the app with its windows shown without taking the front, so that what is typed on this machine meanwhile
/// stays in the window being used; waits for it and exits with its exit code. Its output goes to this process's.
/// </summary>
internal static class Launcher
{
    public static int Run(string[] command)
    {
        var start = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Flags = UseShowWindow | UseStdHandles,
            ShowWindow = ShowNoActivate,
            StdInput = GetStdHandle(StdInputHandle),
            StdOutput = GetStdHandle(StdOutputHandle),
            StdError = GetStdHandle(StdErrorHandle),
        };
        // A path is taken from the working directory, as a shell there would; a bare name is searched for.
        var program = command[0].IndexOfAny(['/', '\\']) >= 0 ? Path.GetFullPath(command[0]) : command[0];
        var line = new StringBuilder(string.Join(' ', command.Skip(1).Prepend(program).Select(Quote)));
        if (!CreateProcess(null, line, IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref start, out var started))
        {
            var error = Marshal.GetLastPInvokeError();
            Console.Error.WriteLine($"'{command[0]}' could not be started: {new System.ComponentModel.Win32Exception(error).Message}");
            return 127;
        }

        CloseHandle(started.Thread);
        WaitForSingleObject(started.Process, uint.MaxValue);
        GetExitCodeProcess(started.Process, out var exitCode);
        CloseHandle(started.Process);
        return (int)exitCode;
    }

    // The rules the C runtime uses to split a command line back into arguments.
    private static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            return argument;
        }

        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes).Append(character);
            backslashes = 0;
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private const int UseShowWindow = 0x1;
    private const int UseStdHandles = 0x100;
    private const short ShowNoActivate = 4;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation started);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
