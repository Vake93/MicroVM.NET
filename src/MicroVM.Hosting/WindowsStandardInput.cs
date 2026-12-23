using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace MicroVM.Hosting;

/// <summary>
/// The standard input handle, read only once a read won't block: a pipe when it has bytes, a console in line mode
/// when a whole line is waiting. A file or NUL never blocks.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsStandardInput : IHostInput
{
    const uint FileTypeChar = 2;
    const uint FileTypePipe = 3;
    const ushort KeyEvent = 1;
    const int PollMs = 10;

    readonly nint _handle = GetStdHandle(-10);

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (_handle is 0 or -1)
            return -1;
        uint type = GetFileType(_handle);
        bool console = type == FileTypeChar && GetConsoleMode(_handle, out _);
        if (type == FileTypePipe || console)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (true)
            {
                int ready =
                    type == FileTypePipe ? PipeBytes()
                    : HasLine() ? buffer.Length
                    : 0;
                if (ready < 0)
                    return -1; // the writer closed the pipe
                if (ready > 0)
                    return ReadFile(buffer[..Math.Min(buffer.Length, ready)]);
                if (waited.ElapsedMilliseconds >= timeoutMs)
                    return 0;
                Thread.Sleep(PollMs);
            }
        }
        return ReadFile(buffer); // a file, NUL or another device: a read returns at once
    }

    int ReadFile(Span<byte> buffer)
    {
        fixed (byte* p = buffer)
            return ReadFile(_handle, p, (uint)buffer.Length, out uint read, 0) && read > 0
                ? (int)read
                : -1;
    }

    /// <summary>Bytes waiting in the pipe; -1 once it is closed and empty.</summary>
    int PipeBytes() =>
        PeekNamedPipe(_handle, null, 0, null, out uint available, null) ? (int)available : -1;

    /// <summary>Whether Enter is among the waiting key presses, so a line-mode read returns without waiting.</summary>
    bool HasLine()
    {
        if (!GetNumberOfConsoleInputEvents(_handle, out uint waiting) || waiting == 0)
            return false;
        InputRecord[] records = new InputRecord[waiting];
        uint count;
        fixed (InputRecord* p = records)
            if (!PeekConsoleInputW(_handle, p, waiting, out count))
                return false;
        foreach (InputRecord r in records.AsSpan(0, (int)count))
            if (r.EventType == KeyEvent && r.KeyDown != 0 && r.UnicodeChar == '\r')
                return true;
        return false;
    }

    public void Dispose() { }

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    struct InputRecord
    {
        [FieldOffset(0)]
        public ushort EventType;

        [FieldOffset(4)]
        public int KeyDown;

        [FieldOffset(14)]
        public ushort UnicodeChar;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(nint handle);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetConsoleMode(nint handle, out uint mode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadFile(
        nint handle,
        byte* buffer,
        uint length,
        out uint read,
        nint overlapped
    );

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekNamedPipe(
        nint handle,
        byte* buffer,
        uint length,
        uint* read,
        out uint available,
        uint* left
    );

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNumberOfConsoleInputEvents(nint handle, out uint count);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekConsoleInputW(
        nint handle,
        InputRecord* records,
        uint length,
        out uint read
    );
}
