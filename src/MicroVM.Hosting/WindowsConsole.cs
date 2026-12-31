using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using static MicroVM.Hosting.WindowsConsoleApi;

namespace MicroVM.Hosting;

/// <summary>The console in VT mode: keys come as VT input with line editing, echo and Ctrl+C handling off.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsConsole : IHostConsole
{
    private const uint EnableProcessedInput = 0x1,
        EnableLineInput = 0x2,
        EnableEchoInput = 0x4,
        EnableMouseInput = 0x10,
        EnableVirtualTerminalInput = 0x200,
        EnableVirtualTerminalProcessing = 0x4,
        DisableNewlineAutoReturn = 0x8,
        Utf8CodePage = 65001;

    private readonly nint _in;
    private readonly nint _out;
    private readonly uint _inMode;
    private readonly uint _outMode;
    private readonly uint _outCodePage;
    private readonly Encoder _utf8 = Encoding.UTF8.GetEncoder();
    private readonly byte[] _pending = new byte[4096];
    private int _pendingStart;
    private int _pendingEnd;
    private int _disposed;

    private WindowsConsole(nint input, nint output, uint inMode, uint outMode, uint outCodePage) =>
        (_in, _out, _inMode, _outMode, _outCodePage) = (
            input,
            output,
            inMode,
            outMode,
            outCodePage
        );

    public (int Columns, int Rows) Size => (Console.WindowWidth, Console.WindowHeight);

    public static WindowsConsole? Open()
    {
        nint input = GetStdHandle(StdInputHandle);
        nint output = GetStdHandle(StdOutputHandle);
        if (!GetConsoleMode(input, out uint inMode) || !GetConsoleMode(output, out uint outMode))
            return null; // redirected
        uint outCodePage = GetConsoleOutputCP();
        WindowsConsole console = new(input, output, inMode, outMode, outCodePage);
        uint raw =
            (
                inMode
                & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput | EnableMouseInput)
            ) | EnableVirtualTerminalInput;
        if (
            !SetConsoleMode(input, raw)
            || !SetConsoleMode(
                output,
                outMode | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn
            )
        )
        {
            console.Dispose();
            return null; // a console host without VT support
        }
        SetConsoleOutputCP(Utf8CodePage);
        return console;
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (_pendingStart == _pendingEnd)
        {
            _pendingStart = _pendingEnd = 0;
            if (WaitForSingleObject(_in, (uint)timeoutMs) != 0)
                return 0;
            ReadKeys();
        }
        int n = Math.Min(buffer.Length, _pendingEnd - _pendingStart);
        _pending.AsSpan(_pendingStart, n).CopyTo(buffer);
        _pendingStart += n;
        return n;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        SetConsoleMode(_in, _inMode);
        SetConsoleMode(_out, _outMode);
        SetConsoleOutputCP(_outCodePage);
    }

    /// <summary>Key-down characters from the waiting input records. VT mode delivers arrows and such as sequences.</summary>
    private void ReadKeys()
    {
        const int MaxRecords = 256; // at most 3 UTF-8 bytes per character, so _pending always has room
        InputRecord* records = stackalloc InputRecord[MaxRecords];
        if (!GetNumberOfConsoleInputEvents(_in, out uint waiting) || waiting == 0)
            return;
        if (!ReadConsoleInputW(_in, records, Math.Min(waiting, MaxRecords), out uint read))
            return;
        Span<char> chars = stackalloc char[MaxRecords * 4];
        int count = 0;
        for (int i = 0; i < read; i++)
        {
            InputRecord r = records[i];
            if (r.EventType != KeyEvent || r.KeyDown == 0 || r.UnicodeChar == 0)
                continue;
            for (int repeat = Math.Clamp((int)r.RepeatCount, 1, 4); repeat > 0; repeat--)
                chars[count++] = (char)r.UnicodeChar;
        }
        // The encoder keeps half of a surrogate pair for the next call.
        _pendingEnd = _utf8.GetBytes(chars[..count], _pending, flush: false);
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleMode(nint handle, uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleOutputCP();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleOutputCP(uint codePage);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadConsoleInputW(
        nint handle,
        InputRecord* records,
        uint length,
        out uint read
    );
}
