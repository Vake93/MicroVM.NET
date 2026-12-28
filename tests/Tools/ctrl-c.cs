#:property AllowUnsafeBlocks=true
// Test helper for Ctrl+C in console apps. Windows only.
//   ctrl-c start <exe> [args...]   start exe in a new hidden console with Ctrl+C enabled; prints its pid
//   ctrl-c send <pid> [break]      attach to that process's console and press Ctrl+C (or Ctrl+Break) on it
//
// "start" clears the inherited "ignore Ctrl+C" flag (set by CREATE_NEW_PROCESS_GROUP, which test runners and IDEs use)
// so the app behaves as it would from a terminal. "send" is a separate process because sending from the test host
// would hit the test host's own console.
using System.Diagnostics;
using System.Runtime.InteropServices;

if (!OperatingSystem.IsWindows() || args.Length < 2)
    return Usage();

switch (args[0])
{
    case "start":
        if (!Native.SetConsoleCtrlHandler(0, false))
            return Fail("SetConsoleCtrlHandler(NULL, FALSE)");
        ProcessStartInfo psi = new(args[1])
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (string a in args[2..])
            psi.ArgumentList.Add(a);
        using (
            Process p = Process.Start(psi)
                ?? throw new InvalidOperationException("Process.Start returned null.")
        )
            Console.WriteLine(p.Id);
        return 0;

    case "send" when uint.TryParse(args[1], out uint pid):
        Native.FreeConsole();
        if (!Native.AttachConsole(pid))
            return Fail("AttachConsole");
        if (!Native.SetConsoleCtrlHandler(0, true))
            return Fail("SetConsoleCtrlHandler(NULL, TRUE)"); // ignore it ourselves
        const uint ctrlCEvent = 0;
        const uint ctrlBreakEvent = 1;
        uint ctrlEvent = args.Length > 2 && args[2] == "break" ? ctrlBreakEvent : ctrlCEvent;
        if (!Native.GenerateConsoleCtrlEvent(ctrlEvent, 0))
            return Fail("GenerateConsoleCtrlEvent");
        Thread.Sleep(500); // stay attached until the event has been delivered
        return 0;

    default:
        return Usage();
}

static int Usage()
{
    Console.Error.WriteLine(
        "usage: ctrl-c start <exe> [args...] | ctrl-c send <pid> [break]   (Windows only)"
    );
    return 2;
}

static int Fail(string what)
{
    Console.Error.WriteLine($"{what} failed: Win32 error {Marshal.GetLastPInvokeError()}");
    return 1;
}

internal static partial class Native
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FreeConsole();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachConsole(uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetConsoleCtrlHandler(
        nint handler,
        [MarshalAs(UnmanagedType.Bool)] bool add
    );

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);
}
