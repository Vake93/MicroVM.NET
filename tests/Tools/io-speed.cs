#:project ../../src/MicroVM/MicroVM.csproj
// Measures the calls that exec-speed.cs doesn't: starting processes one by one and many at a time, files in and out,
// connections to a server in the guest, terminals, and RunInteractiveAsync with piped input and output. Compares staged
// runtimes, as exec-speed.cs does. To compare changes to the library itself, build the old tool first and run both.
//
//   dotnet run tests/Tools/io-speed.cs -c Release -- [--runs N] [--cpus N] [--only TEXT] <runtime folder>...
//
// The first round isn't counted. Run it while the machine is idle.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using MicroVM;

const int MB = 1024 * 1024;
const int ServerPort = 5000;

// The first byte of a connection picks what it does. u64 = little-endian byte count.
//   e: echoes everything    d<u64>: sends that much    u: reads to the end, then sends how much it was
const string Server = """
    import socket, struct, threading

    def serve(c):
        c.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        buffer = bytearray(1 << 20)
        kind = c.recv(1)
        if kind == b"e":
            while n := c.recv_into(buffer):
                c.sendall(memoryview(buffer)[:n])
        elif kind == b"d":
            left = struct.unpack("<Q", c.recv(8, socket.MSG_WAITALL))[0]
            while left > 0:
                n = min(left, len(buffer))
                c.sendall(memoryview(buffer)[:n])
                left -= n
        elif kind == b"u":
            total = 0
            while n := c.recv_into(buffer):
                total += n
            c.sendall(struct.pack("<Q", total))
        c.close()

    s = socket.create_server(("0.0.0.0", 5000), backlog=128)
    print("ready", flush=True)
    while True:
        threading.Thread(target=serve, args=(s.accept()[0],), daemon=True).start()
    """;

if (args is ["--interactive", string runtime, string cpuCount, .. string[] guestCommand])
{
    await using LinuxVm vm = await LinuxVm.StartAsync(
        Options(runtime, int.Parse(cpuCount, CultureInfo.InvariantCulture)) with
        {
            Network = null,
        }
    );
    return await vm.RunInteractiveAsync(guestCommand);
}

int runs = 3;
int cpus = 2;
string? only = null;
List<string> folders = [];
Queue<string> rest = new(args);
bool valid = true;
while (rest.TryDequeue(out string? arg))
{
    if (arg == "--runs")
        valid &= rest.TryDequeue(out string? n) && int.TryParse(n, out runs) && runs > 0;
    else if (arg == "--cpus")
        valid &= rest.TryDequeue(out string? n) && int.TryParse(n, out cpus) && cpus > 0;
    else if (arg == "--only")
        valid &= rest.TryDequeue(out only);
    else
        folders.Add(arg);
}
string? missing = folders.Find(folder => !File.Exists(Path.Combine(folder, "VERSIONS.txt")));
if (missing is not null)
    Console.Error.WriteLine($"{missing} isn't a staged runtime: it has no VERSIONS.txt.");
if (!valid || folders.Count == 0 || missing is not null)
{
    Console.Error.WriteLine(
        "usage: io-speed [--runs N] [--cpus N] [--only TEXT] <runtime folder>..."
    );
    return 2;
}

(string Name, string Unit, Func<LinuxVm, CancellationToken, Task<double>> Measure)[] tests =
[
    ("exec true, one by one", "ms", ExecAsync),
    ("exec true, 20 ms apart", "ms", ExecApartAsync),
    ("exec true, 8 at a time", "/s", ParallelExecAsync),
    ("start a process", "ms", StartAsync),
    ("write a 1 KB file", "ms", WriteSmallAsync),
    ("read a 1 KB file", "ms", ReadSmallAsync),
    ("write a 256 MB file", "MB/s", WriteLargeAsync),
    ("read a 256 MB file", "MB/s", ReadLargeAsync),
    ("read 64 MB into memory", "MB/s", ReadIntoMemoryAsync),
    ("connect: open and close", "us", OpenAsync),
    ("connect: 1 byte echo", "us", (vm, ct) => EchoAsync(vm, forwarded: false, ct)),
    ("connect: download", "MB/s", (vm, ct) => DownloadAsync(vm, forwarded: false, ct)),
    ("connect: upload", "MB/s", (vm, ct) => UploadAsync(vm, forwarded: false, ct)),
    ("port: 1 byte echo", "us", (vm, ct) => EchoAsync(vm, forwarded: true, ct)),
    ("port: download", "MB/s", (vm, ct) => DownloadAsync(vm, forwarded: true, ct)),
    ("port: upload", "MB/s", (vm, ct) => UploadAsync(vm, forwarded: true, ct)),
    ("terminal: key echo", "us", TerminalEchoAsync),
    ("terminal: output", "MB/s", TerminalOutputAsync),
];
string[] interactive = ["piped: 1 byte echo", "piped: input", "piped: output"];
string[] interactiveUnits = ["us", "MB/s", "MB/s"];
if (only is not null)
    tests = [.. tests.Where(test => test.Name.Contains(only, StringComparison.Ordinal))];
bool measureInteractive =
    only is null || interactive.Any(name => name.Contains(only, StringComparison.Ordinal));

int rows = tests.Length + (measureInteractive ? interactive.Length : 0);
List<double>[,] results = new List<double>[folders.Count, rows];
for (int i = 0; i < folders.Count; i++)
for (int t = 0; t < rows; t++)
    results[i, t] = [];

for (int round = 0; round <= runs; round++)
{
    Console.Error.Write($"\rround {round} of {runs}");
    for (int i = 0; i < folders.Count; i++)
    {
        // Every other round in reverse, so none always comes right after the same one.
        int index = round % 2 == 0 ? i : folders.Count - 1 - i;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        if (tests.Length > 0)
        {
            await using LinuxVm vm = await LinuxVm.StartAsync(
                Options(folders[index], cpus),
                timeout.Token
            );
            await using IVmProcess server = await vm.StartProcessAsync(
                ["python3", "-c", Server],
                timeout.Token
            );
            await server.StandardOutput.ReadExactlyAsync(new byte[6], timeout.Token);
            for (int t = 0; t < tests.Length; t++)
            {
                double value = await tests[t].Measure(vm, timeout.Token);
                if (round > 0)
                    results[index, t].Add(value);
            }
        }
        if (!measureInteractive)
            continue;
        double[] piped = await InteractiveAsync(folders[index], cpus, timeout.Token);
        for (int t = 0; round > 0 && t < piped.Length; t++)
            results[index, tests.Length + t].Add(piped[t]);
    }
}
Console.Error.WriteLine();

Console.WriteLine($"Medians of {runs} runs with {cpus} CPUs, and their range");
for (int i = 0; i < folders.Count; i++)
    Console.WriteLine($"  {i + 1}: {folders[i]}");
Console.WriteLine(
    $"{"", 32}" + string.Concat(folders.Select((_, i) => $"{i + 1, 8}{"range", 14}"))
);
for (int t = 0; t < rows; t++)
{
    (string name, string unit) =
        t < tests.Length
            ? (tests[t].Name, tests[t].Unit)
            : (interactive[t - tests.Length], interactiveUnits[t - tests.Length]);
    string line = $"{$"{name} ({unit})", -32}";
    for (int i = 0; i < folders.Count; i++)
    {
        List<double> values = results[i, t];
        string range = $"{Number(values.Min())}-{Number(values.Max())}";
        line += $"{Number(Median(values)), 8}{range, 14}";
    }
    Console.WriteLine(line);
}
return 0;

static LinuxVmOptions Options(string folder, int cpus) =>
    new()
    {
        Image = "python:3-alpine",
        StartMainProcess = false,
        Cpus = cpus,
        MemoryMb = 2048,
        Network = new() { Ports = { new(HostPort: 0, GuestPort: ServerPort) } },
        RuntimeDirectory = Path.GetFullPath(folder),
    };

/// <summary>The median of <paramref name="count"/> calls, in microseconds.</summary>
static async Task<double> TimeAsync(int count, Func<Task> call, int pauseMs = 0)
{
    List<double> times = [];
    for (int i = 0; i < count; i++)
    {
        if (pauseMs > 0)
            await Task.Delay(pauseMs);
        long began = Stopwatch.GetTimestamp();
        await call();
        times.Add(Stopwatch.GetElapsedTime(began).TotalMicroseconds);
    }
    return Median(times);
}

static async Task<double> ExecAsync(LinuxVm vm, CancellationToken ct) =>
    await TimeAsync(200, () => vm.ExecAsync(["true"], ct)) / 1000;

static async Task<double> ExecApartAsync(LinuxVm vm, CancellationToken ct) =>
    await TimeAsync(30, () => vm.ExecAsync(["true"], ct), pauseMs: 20) / 1000;

static async Task<double> ParallelExecAsync(LinuxVm vm, CancellationToken ct)
{
    const int Loops = 8;
    const int Each = 50;
    long began = Stopwatch.GetTimestamp();
    await Task.WhenAll(
        Enumerable
            .Range(0, Loops)
            .Select(async _ =>
            {
                for (int i = 0; i < Each; i++)
                    await vm.ExecAsync(["true"], ct);
            })
    );
    return Loops * Each / Stopwatch.GetElapsedTime(began).TotalSeconds;
}

static async Task<double> StartAsync(LinuxVm vm, CancellationToken ct)
{
    List<double> times = [];
    for (int i = 0; i < 100; i++)
    {
        long began = Stopwatch.GetTimestamp();
        IVmProcess process = await vm.StartProcessAsync(["true"], ct);
        times.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
        await process.WaitForExitAsync(ct);
        await process.DisposeAsync();
    }
    return Median(times);
}

static async Task<double> WriteSmallAsync(LinuxVm vm, CancellationToken ct) =>
    await TimeAsync(100, () =>
        vm.WriteFileAsync("/tmp/small", new byte[1024], cancellationToken: ct)
    ) / 1000;

static async Task<double> ReadSmallAsync(LinuxVm vm, CancellationToken ct) =>
    await TimeAsync(100, () => vm.ReadFileAsync("/tmp/small", ct)) / 1000;

static async Task<double> WriteLargeAsync(LinuxVm vm, CancellationToken ct)
{
    byte[] content = new byte[256 * MB];
    long began = Stopwatch.GetTimestamp();
    await vm.WriteFileAsync("/tmp/large", content, cancellationToken: ct);
    return 256 / Stopwatch.GetElapsedTime(began).TotalSeconds;
}

static async Task<double> ReadLargeAsync(LinuxVm vm, CancellationToken ct)
{
    long began = Stopwatch.GetTimestamp();
    await vm.ReadFileAsync("/tmp/large", Stream.Null, ct);
    double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
    await vm.ExecAsync(["rm", "/tmp/large"], ct);
    return 256 / seconds;
}

/// <summary>The most that ReadFileAsync takes without a limit of the caller's own.</summary>
static async Task<double> ReadIntoMemoryAsync(LinuxVm vm, CancellationToken ct)
{
    const int Reads = 4;
    await vm.WriteFileAsync("/tmp/medium", new byte[64 * MB], cancellationToken: ct);
    long began = Stopwatch.GetTimestamp();
    for (int i = 0; i < Reads; i++)
        await vm.ReadFileAsync("/tmp/medium", ct);
    double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
    await vm.ExecAsync(["rm", "/tmp/medium"], ct);
    return Reads * 64 / seconds;
}

static async Task<Stream> ConnectAsync(LinuxVm vm, bool forwarded, CancellationToken ct)
{
    if (!forwarded)
        return await vm.ConnectAsync(ServerPort, ct);
    TcpClient client = new() { NoDelay = true };
    await client.ConnectAsync("127.0.0.1", vm.Ports[0].HostPort, ct);
    return client.GetStream();
}

static Task<double> OpenAsync(LinuxVm vm, CancellationToken ct) => TimeAsync(100, async () =>
    {
        await using VmConnection connection = await vm.ConnectAsync(ServerPort, ct);
    });

static async Task<double> EchoAsync(LinuxVm vm, bool forwarded, CancellationToken ct)
{
    await using Stream connection = await ConnectAsync(vm, forwarded, ct);
    await connection.WriteAsync("e"u8.ToArray(), ct);
    byte[] one = new byte[1];
    return await TimeAsync(500, async () =>
    {
        await connection.WriteAsync(one, ct);
        await connection.ReadExactlyAsync(one, ct);
    });
}

static async Task<double> DownloadAsync(LinuxVm vm, bool forwarded, CancellationToken ct)
{
    const long Size = 1024L * MB;
    await using Stream connection = await ConnectAsync(vm, forwarded, ct);
    byte[] request = new byte[9];
    request[0] = (byte)'d';
    BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(1), Size);
    long began = Stopwatch.GetTimestamp();
    await connection.WriteAsync(request, ct);
    byte[] buffer = new byte[MB / 4];
    for (long left = Size; left > 0; )
    {
        int n = await connection.ReadAsync(buffer, ct);
        if (n == 0)
            throw new EndOfStreamException($"The download ended {left} bytes early.");
        left -= n;
    }
    return Size / MB / Stopwatch.GetElapsedTime(began).TotalSeconds;
}

static async Task<double> UploadAsync(LinuxVm vm, bool forwarded, CancellationToken ct)
{
    const long Size = 512L * MB;
    await using Stream connection = await ConnectAsync(vm, forwarded, ct);
    byte[] buffer = new byte[MB / 4];
    long began = Stopwatch.GetTimestamp();
    await connection.WriteAsync("u"u8.ToArray(), ct);
    for (long sent = 0; sent < Size; sent += buffer.Length)
        await connection.WriteAsync(buffer, ct);
    if (connection is VmConnection inVm)
        await inVm.CompleteWritesAsync(ct);
    else
        ((NetworkStream)connection).Socket.Shutdown(SocketShutdown.Send);
    byte[] reply = new byte[8];
    await connection.ReadExactlyAsync(reply, ct);
    double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
    long received = BinaryPrimitives.ReadInt64LittleEndian(reply);
    return received == Size
        ? Size / MB / seconds
        : throw new InvalidOperationException($"The server got {received} of {Size} bytes.");
}

/// <summary>The terminal itself echoes a key, before the program reads it.</summary>
static async Task<double> TerminalEchoAsync(LinuxVm vm, CancellationToken ct)
{
    await using IVmProcess cat = await vm.StartProcessAsync(
        ["cat"],
        new() { Terminal = new(80, 24) },
        ct
    );
    byte[] key = "x"u8.ToArray();
    return await TimeAsync(300, async () =>
    {
        await cat.StandardInput.WriteAsync(key, ct);
        await cat.StandardOutput.ReadExactlyAsync(key, ct);
    });
}

static async Task<double> TerminalOutputAsync(LinuxVm vm, CancellationToken ct)
{
    const int Lines = 256 * 1024;
    await vm.WriteFileAsync(
        "/tmp/lines",
        Encoding.ASCII.GetBytes(
            string.Concat(Enumerable.Repeat(new string('x', 63) + "\n", Lines))
        ),
        cancellationToken: ct
    );
    await using IVmProcess cat = await vm.StartProcessAsync(
        ["cat", "/tmp/lines"],
        new() { Terminal = new(80, 24) },
        ct
    );
    long began = Stopwatch.GetTimestamp();
    byte[] buffer = new byte[MB / 4];
    long received = 0;
    int n;
    while ((n = await cat.StandardOutput.ReadAsync(buffer, ct)) > 0)
        received += n;
    double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
    return received == Lines * 65L // the terminal adds a carriage return
        ? (double)received / MB / seconds
        : throw new InvalidOperationException($"The terminal printed {received} bytes.");
}

/// <summary>
/// This program again, as an app that calls RunInteractiveAsync with its standard streams piped. The guest reads
/// 128 MB, writes 256 MB, then echoes.
/// </summary>
static async Task<double[]> InteractiveAsync(string folder, int cpus, CancellationToken ct)
{
    const int InputMb = 128;
    const int OutputMb = 256;
    ProcessStartInfo start = new(
        Environment.ProcessPath ?? throw new InvalidOperationException("No path to this program.")
    )
    {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
    };
    string script =
        $"echo ready; dd of=/dev/null bs=64k count={InputMb * 16} iflag=fullblock 2>/dev/null; echo done; "
        + $"dd if=/dev/zero bs=1M count={OutputMb} 2>/dev/null; exec cat";
    foreach (
        string argument in (string[])
            [
                "--interactive",
                folder,
                cpus.ToString(CultureInfo.InvariantCulture),
                "sh",
                "-c",
                script,
            ]
    )
        start.ArgumentList.Add(argument);
    using Process app = Process.Start(start)
        ?? throw new InvalidOperationException("Process.Start returned null.");
    try
    {
        Stream input = app.StandardInput.BaseStream;
        Stream output = app.StandardOutput.BaseStream;
        await output.ReadExactlyAsync(new byte[6], ct); // ready
        byte[] buffer = new byte[MB / 4];

        long began = Stopwatch.GetTimestamp();
        for (int i = 0; i < InputMb * 4; i++)
            await input.WriteAsync(buffer, ct);
        await input.FlushAsync(ct);
        await output.ReadExactlyAsync(new byte[5], ct); // done
        double inputSpeed = InputMb / Stopwatch.GetElapsedTime(began).TotalSeconds;

        began = Stopwatch.GetTimestamp();
        for (int i = 0; i < OutputMb * 4; i++)
            await output.ReadExactlyAsync(buffer, ct);
        double outputSpeed = OutputMb / Stopwatch.GetElapsedTime(began).TotalSeconds;

        // With pauses, as from a program that thinks before it asks.
        byte[] one = new byte[1];
        double echo = await TimeAsync(
            50,
            async () =>
            {
                await input.WriteAsync(one, ct);
                await input.FlushAsync(ct);
                await output.ReadExactlyAsync(one, ct);
            },
            pauseMs: 5
        );
        app.StandardInput.Close();
        await app.WaitForExitAsync(ct);
        return [echo, inputSpeed, outputSpeed];
    }
    finally
    {
        if (!app.HasExited)
            app.Kill();
    }
}

static string Number(double value) =>
    value.ToString(value < 100 ? "F2" : "F0", CultureInfo.InvariantCulture);

static double Median(List<double> values)
{
    double[] sorted = [.. values.Order()];
    int middle = sorted.Length / 2;
    return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
}
