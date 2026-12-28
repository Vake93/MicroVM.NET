#:project ../../src/MicroVM/MicroVM.csproj
// Compares VM start and stop times between staged runtimes, for example before and after a kernel or openvmm update.
//
//   (copy artifacts/runtime/<rid> to another folder, update, and stage the new one)
//   dotnet run tests/Tools/start-time.cs -c Release -- [--runs N] [--image IMAGE] <old runtime folder> <new one>...
//
// It starts the runtimes in turn, so that a change in the machine's load affects all of them. The first round isn't
// counted. Run it while the machine is idle. The phases are those of the microvm.vm.start.phase.duration metric.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using MicroVM;

int runs = 20;
string image = "alpine";
List<string> folders = [];
Queue<string> rest = new(args);
bool valid = true;
while (rest.TryDequeue(out string? arg))
{
    if (arg == "--runs")
        valid &= rest.TryDequeue(out string? n) && int.TryParse(n, out runs) && runs > 0;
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
    Console.Error.WriteLine("usage: start-time [--runs N] [--image IMAGE] <runtime folder>...");
    return 2;
}

// Milliseconds of the current start, by phase.
Dictionary<string, double> phases = [];
using MeterListener listener = new();
listener.InstrumentPublished = (instrument, l) =>
{
    if (instrument.Name == "microvm.vm.start.phase.duration")
        l.EnableMeasurementEvents(instrument);
};
listener.SetMeasurementEventCallback<double>(
    (_, seconds, tags, _) =>
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag is { Key: "microvm.vm.start.phase", Value: string phase })
                phases[phase] = seconds * 1000;
        }
    }
);
listener.Start();

string[] columns = ["start", "image", "create", "boot", "stop"];
Dictionary<string, List<double>>[] results =
[
    .. folders.Select(_ => columns.ToDictionary(column => column, _ => new List<double>())),
];
for (int round = 0; round <= runs; round++)
{
    Console.Error.Write($"\rround {round} of {runs}");
    for (int i = 0; i < folders.Count; i++)
    {
        // Every other round in reverse, so none always comes right after the same one.
        int index = round % 2 == 0 ? i : folders.Count - 1 - i;
        (double start, double stop) = await RunOnceAsync(folders[index]);
        if (round == 0)
            continue;
        phases["start"] = start;
        phases["stop"] = stop;
        foreach (string column in columns)
            results[index][column].Add(phases[column]);
    }
}
Console.Error.WriteLine();

Console.WriteLine(
    $"Median milliseconds of {runs} runs of {image}, and the range of the whole start"
);
Console.WriteLine(string.Concat(columns.Select(column => $"{column, 8}")) + "  start range");
for (int i = 0; i < folders.Count; i++)
{
    List<double> starts = results[i]["start"];
    string kernel = File.ReadLines(Path.Combine(folders[i], "VERSIONS.txt"))
        .First(line => line.StartsWith("kernel=", StringComparison.Ordinal));
    Console.WriteLine(
        string.Create(
            CultureInfo.InvariantCulture,
            $"{string.Concat(columns.Select(column => $"{Median(results[i][column]), 8:F0}"))}  {starts.Min():F0}-{starts.Max():F0}  {folders[i]} ({kernel})"
        )
    );
}
return 0;

async Task<(double Start, double Stop)> RunOnceAsync(string folder)
{
    using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(5)); // the first start may download the image
    phases.Clear();
    long began = Stopwatch.GetTimestamp();
    await using LinuxVm vm = await LinuxVm.StartAsync(
        new()
        {
            Image = image,
            StartMainProcess = false,
            RuntimeDirectory = Path.GetFullPath(folder),
        },
        timeout.Token
    );
    double start = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
    began = Stopwatch.GetTimestamp();
    await vm.StopAsync(cancellationToken: timeout.Token);
    return (start, Stopwatch.GetElapsedTime(began).TotalMilliseconds);
}

static double Median(List<double> values)
{
    double[] sorted = [.. values.Order()];
    int middle = sorted.Length / 2;
    return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
}
