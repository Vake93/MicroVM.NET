using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static MicroVM.Hosting.WindowsConsoleApi;

namespace MicroVM.Hosting;

/// <summary>
/// The standard input handle, read only once a read won't block: a pipe when it has bytes, a console in line mode
/// when a whole line is waiting. A file or NUL never blocks. While a read of a pipe waits, others who ask Windows about
/// the handle wait too, such as every child process that inherits it and starts.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsStandardInput : IHostInput
{
    private const uint FileTypeChar = 2;
    private const uint FileTypePipe = 3;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 2;
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    private const uint INFINITE = 0xFFFFFFFF;
    private static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(0.5);
    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(10);

    private readonly nint _handle = GetStdHandle(StdInputHandle);

    private readonly nint _timer = CreateWaitableTimerExW(
        0,
        0,
        CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
        TIMER_ALL_ACCESS
    );

    private long _lastInput = Stopwatch.GetTimestamp();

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
                {
                    int read = ReadFile(buffer[..Math.Min(buffer.Length, ready)]);
                    _lastInput = Stopwatch.GetTimestamp();
                    return read;
                }
                if (waited.ElapsedMilliseconds >= timeoutMs)
                    return 0;
                WaitForMore(Stopwatch.GetElapsedTime(_lastInput));
            }
        }
        return ReadFile(buffer); // a file, NUL or another device: a read returns at once
    }

    public void Dispose()
    {
        if (_timer != 0)
            CloseHandle(_timer);
    }

    /// <summary>
    /// Looks again soon after input, as a busy writer refills the pipe at once and an answer often follows a question. The
    /// longer it has been <paramref name="quiet"/>, the less a longer wait adds.
    /// </summary>
    private void WaitForMore(TimeSpan quiet)
    {
        if (quiet.TotalMilliseconds < 1)
        {
            Thread.Yield();
            return;
        }
        long wait = Math.Clamp(quiet.Ticks / 16, ShortestWait.Ticks, LongestWait.Ticks);
        long due = -wait; // relative, in the 100 ns units that ticks are
        // Thread.Sleep takes up to 16 ms, whatever it is given.
        if (_timer == 0 || !SetWaitableTimer(_timer, &due, 0, 0, 0, false))
            Thread.Sleep(TimeSpan.FromTicks(wait));
        else
            _ = WaitForSingleObject(_timer, INFINITE);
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

    [LibraryImport("kernel32.dll")]
    private static partial nint CreateWaitableTimerExW(
        nint attributes,
        nint name,
        uint flags,
        uint access
    );

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(
        nint timer,
        long* dueTime,
        int period,
        nint routine,
        nint argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume
    );

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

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
