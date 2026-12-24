using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>The console declarations <see cref="WindowsConsole"/> and <see cref="WindowsStandardInput"/> share.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsConsoleApi
{
    public const int StdInputHandle = -10;
    public const int StdOutputHandle = -11;
    public const ushort KeyEvent = 1;

    /// <summary>INPUT_RECORD, with the fields of its KEY_EVENT_RECORD that are read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    public struct InputRecord
    {
        [FieldOffset(0)]
        public ushort EventType;

        [FieldOffset(4)]
        public int KeyDown;

        [FieldOffset(8)]
        public ushort RepeatCount;

        [FieldOffset(14)]
        public ushort UnicodeChar;
    }

    [LibraryImport("kernel32.dll")]
    public static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNumberOfConsoleInputEvents(nint handle, out uint count);
}
