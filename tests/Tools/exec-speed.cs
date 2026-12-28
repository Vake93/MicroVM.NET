#:project ../../src/MicroVM/MicroVM.csproj
// Measures commands in a running VM: how long one takes, how fast its input and output move, and how fast the
// temporary disk is. Compares staged runtimes, for example before and after a change to the agent or openvmm.
//
//   (copy artifacts/runtime/<rid> to another folder, update, and stage the new one)
//   dotnet run tests/Tools/exec-speed.cs -c Release -- [--runs N] [--cpus N] [--image IMAGE] [--only TEXT] <runtime folder>...
//
// It uses the runtimes in turn, so that a change in the machine's load affects all of them. The first round isn't
// counted. Run it while the machine is idle.

using System.Diagnostics;
using System.Globalization;
using MicroVM;

const int MB = 1024 * 1024;
int runs = 5;
int cpus = 2;
string? only = null;
string image = "alpine";
List<string> folders = [];
Queue<string> rest = new(args);
bool valid = true;
while (rest.TryDequeue(out string? arg))
{
    if (arg == "--runs")
        valid &= rest.TryDequeue(out string? n) && int.TryParse(n, out runs) && runs > 0;
    else if (arg == "--only")
        valid &= rest.TryDequeue(out only);
    else if (arg == "--cpus")
        valid &= rest.TryDequeue(out string? n) && int.TryParse(n, out cpus) && cpus > 0;
    else if (arg != "--image")
        folders.Add(arg);
    else if (rest.TryDequeue(out string? name))
        image = name;
    else
        valid = false;
}
string? missing = folders.Find(folder => !File.Exists(Path.Combine(folder, "VERSIONS.txt")));
if (missing is not null)
    Console.Error.WriteLine($"{missing} isn't a staged runtime: it has no VERSIONS.txt.");
if (!valid || folders.Count == 0 || missing is not null)
{
    Console.Error.WriteLine(
        "usage: exec-speed [--runs N] [--cpus N] [--image IMAGE] [--only TEXT] <runtime folder>..."
    );
    return 2;
}

(string Name, string Unit, Func<LinuxVm, CancellationToken, Task<double>> Measure)[] tests =
[
    ("exec true", "ms", ExecAsync),
    ("echo of 1 byte", "us", EchoAsync),
    ("output", "MB/s", OutputAsync),
    ("input", "MB/s", InputAsync),
    ("input and output", "MB/s", RoundTripAsync),
    ("output in lines", "MB/s", LinesAsync),
    ("disk write", "MB/s", DiskWriteAsync),
    ("disk read", "MB/s", DiskReadAsync),
    ("5000 files: create", "ms", CreateFilesAsync),
    ("5000 files: remove", "ms", RemoveFilesAsync),
];
if (only is not null)
    tests = [.. tests.Where(test => test.Name.Contains(only, StringComparison.Ordinal))];
List<double>[,] results = new List<double>[folders.Count, tests.Length];
for (int i = 0; i < folders.Count; i++)
for (int t = 0; t < tests.Length; t++)
    results[i, t] = [];

for (int round = 0; round <= runs; round++)
{
    Console.Error.Write($"\rround {round} of {runs}");
    for (int i = 0; i < folders.Count; i++)
    {
        // Every other round in reverse, so none always comes right after the same one.
        int index = round % 2 == 0 ? i : folders.Count - 1 - i;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5));
        await using TempDisk disk = await TempDisk.CreateAsync(
            4L * 1024 * MB,
            cancellationToken: timeout.Token
        );
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new()
            {
                Image = image,
                StartMainProcess = false,
                Cpus = cpus,
                MemoryMb = 1024,
                TempDisk = disk,
                Network = null,
                RuntimeDirectory = Path.GetFullPath(folders[index]),
            },
            timeout.Token
        );
        for (int t = 0; t < tests.Length; t++)
        {
            double value = await tests[t].Measure(vm, timeout.Token);
            if (round > 0)
                results[index, t].Add(value);
        }
    }
}
Console.Error.WriteLine();

Console.WriteLine($"Medians of {runs} runs of {image} with {cpus} CPUs, and their range");
for (int i = 0; i < folders.Count; i++)
    Console.WriteLine($"  {i + 1}: {folders[i]}");
Console.WriteLine(
    $"{"", 26}" + string.Concat(folders.Select((_, i) => $"{i + 1, 8}{"range", 14}"))
);
for (int t = 0; t < tests.Length; t++)
{
    string line = $"{$"{tests[t].Name} ({tests[t].Unit})", -26}";
    for (int i = 0; i < folders.Count; i++)
    {
        List<double> values = results[i, t];
        string range = $"{Number(values.Min())}-{Number(values.Max())}";
        line += $"{Number(Median(values)), 8}{range, 14}";
    }
    Console.WriteLine(line);
}
return 0;

static async Task<double> ExecAsync(LinuxVm vm, CancellationToken ct)
{
    List<double> times = [];
    for (int i = 0; i < 30; i++)
    {
        long began = Stopwatch.GetTimestamp();
        await vm.ExecAsync(["true"], ct);
        times.Add(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
    }
    return Median(times);
}

static async Task<double> EchoAsync(LinuxVm vm, CancellationToken ct)
{
    await using IVmProcess cat = await vm.StartProcessAsync(new() { Command = ["cat"] }, ct);
    byte[] one = new byte[1];
    List<double> times = [];
    for (int i = 0; i < 500; i++)
    {
        long began = Stopwatch.GetTimestamp();
        await cat.StandardInput.WriteAsync(one, ct);
        await cat.StandardOutput.ReadExactlyAsync(one, ct);
        times.Add(Stopwatch.GetElapsedTime(began).TotalMicroseconds);
    }
    return Median(times);
}

static Task<double> OutputAsync(LinuxVm vm, CancellationToken ct) =>
    TransferAsync(
        vm,
        512,
        ["dd", "if=/dev/zero", "bs=1M", "count=512"],
        input: false,
        output: true,
        ct
    );

static Task<double> InputAsync(LinuxVm vm, CancellationToken ct) =>
    TransferAsync(vm, 512, ["sh", "-c", "cat > /dev/null"], input: true, output: false, ct);

static Task<double> RoundTripAsync(LinuxVm vm, CancellationToken ct) =>
    TransferAsync(vm, 256, ["cat"], input: true, output: true, ct);

// awk flushes after every line, so each is a write of its own.
static Task<double> LinesAsync(LinuxVm vm, CancellationToken ct) =>
    TransferAsync(
        vm,
        4,
        ["awk", "BEGIN { for (i = 0; i < 65536; i++) { printf \"%063d\\n\", i; fflush() } }"],
        input: false,
        output: true,
        ct
    );

/// <summary>MB/s through a command that reads or writes <paramref name="megabytes"/>, from its start to its exit.</summary>
static async Task<double> TransferAsync(
    LinuxVm vm,
    int megabytes,
    string[] command,
    bool input,
    bool output,
    CancellationToken ct
)
{
    await using IVmProcess process = await vm.StartProcessAsync(new() { Command = command }, ct);
    long began = Stopwatch.GetTimestamp();
    Task sending = input ? Task.Run(SendAsync, ct) : Task.CompletedTask;
    byte[] buffer = new byte[MB / 4];
    long received = 0;
    int n;
    while ((n = await process.StandardOutput.ReadAsync(buffer, ct)) > 0)
        received += n;
    await sending;
    int exitCode = await process.WaitForExitAsync(ct);
    double seconds = Stopwatch.GetElapsedTime(began).TotalSeconds;
    if (exitCode != 0 || received != (output ? (long)megabytes * MB : 0))
        throw new InvalidOperationException(
            $"{command[0]} ended with {exitCode} after {received} bytes of output."
        );
    return megabytes / seconds;

    async Task SendAsync()
    {
        byte[] chunk = new byte[MB];
        for (int i = 0; i < megabytes; i++)
            await process.StandardInput.WriteAsync(chunk, ct);
        await process.StandardInput.DisposeAsync();
    }
}

static async Task<double> DiskWriteAsync(LinuxVm vm, CancellationToken ct) =>
    1024e3
    / await ShellAsync(vm, "dd if=/dev/zero of=/big bs=1M count=1024 conv=fsync 2>/dev/null", ct);

static async Task<double> DiskReadAsync(LinuxVm vm, CancellationToken ct)
{
    await ShellAsync(vm, "echo 3 > /proc/sys/vm/drop_caches", ct);
    double ms = await ShellAsync(vm, "cat /big > /dev/null", ct);
    await ShellAsync(vm, "rm /big", ct);
    return 1024e3 / ms;
}

static Task<double> CreateFilesAsync(LinuxVm vm, CancellationToken ct) =>
    ShellAsync(
        vm,
        "mkdir /many && cd /many && for i in $(seq 5000); do echo $i > $i; done; sync",
        ct
    );

static async Task<double> RemoveFilesAsync(LinuxVm vm, CancellationToken ct)
{
    await ShellAsync(vm, "echo 3 > /proc/sys/vm/drop_caches", ct);
    return await ShellAsync(vm, "cat /many/* > /dev/null && rm -r /many && sync", ct);
}

/// <summary>Milliseconds a shell command takes.</summary>
static async Task<double> ShellAsync(LinuxVm vm, string script, CancellationToken ct)
{
    long began = Stopwatch.GetTimestamp();
    ExecResult result = await vm.ExecAsync(["sh", "-c", script], ct);
    double ms = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
    if (result.ExitCode != 0)
        throw new InvalidOperationException($"'{script}' failed: {result.StandardError}");
    return ms;
}

static string Number(double value) =>
    value.ToString(value < 100 ? "F1" : "F0", CultureInfo.InvariantCulture);

static double Median(List<double> values)
{
    double[] sorted = [.. values.Order()];
    int middle = sorted.Length / 2;
    return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
}
