using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static MicroVM.Hosting.WindowsConsoleApi;

namespace MicroVM.Hosting;

/// <summary>
/// The standard input handle, read only once a read won't block: a pipe when it has bytes, a console in line mode
/// when a whole line is waiting. A file or NUL never blocks.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsStandardInput : IHostInput
{
    private const uint FileTypeChar = 2;
    private const uint FileTypePipe = 3;
    private const int PollMs = 10;

    private readonly nint _handle = GetStdHandle(StdInputHandle);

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
                // A busy writer refills the pipe at once, and a sleep takes up to 16 ms, for as little as 4 KiB.
                if (waited.ElapsedMilliseconds < 1)
                    Thread.Yield();
                else
                    Thread.Sleep(PollMs);
            }
        }
        return ReadFile(buffer); // a file, NUL or another device: a read returns at once
    }

    private int ReadFile(Span<byte> buffer)
    {
        fixed (byte* p = buffer)
            return ReadFile(_handle, p, (uint)buffer.Length, out uint read, 0) && read > 0
                ? (int)read
                : -1;
    }

    /// <summary>Bytes waiting in the pipe; -1 once it is closed and empty.</summary>
    private int PipeBytes() =>
        PeekNamedPipe(_handle, null, 0, null, out uint available, null) ? (int)available : -1;

    /// <summary>Whether Enter is among the waiting key presses, so a line-mode read returns without waiting.</summary>
    private bool HasLine()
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

    [LibraryImport("kernel32.dll")]
    private static partial uint GetFileType(nint handle);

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
    private static partial bool PeekConsoleInputW(
        nint handle,
        InputRecord* records,
        uint length,
        out uint read
    );
}
