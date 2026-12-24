#:package Microsoft.Diagnostics.Tracing.TraceEvent
#:property PublishAot=false

// Profiling helper: summarises the allocation samples (GCAllocationTick) in an EventPipe trace, by type, by the first
// MicroVM frame on the stack, and by both.
//
//   dotnet dotnet-trace collect --profile gc-verbose -o x.nettrace -- <app> <args>
//   dotnet run tests/Tools/alloc-report.cs -c Release -- x.nettrace [top N]

using System.Globalization;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args.Length is < 1 or > 2)
{
    Console.Error.WriteLine("usage: alloc-report <trace.nettrace> [top N]");
    return 2;
}
int top = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 25;
string etlx = TraceLog.CreateFromEventPipeDataFile(args[0]);

Dictionary<string, long> byType = [];
Dictionary<string, long> byFrame = [];
Dictionary<string, long> byTypeAndFrames = [];
long total = 0;
int gcs = 0;
using (TraceLog log = new(etlx))
{
    foreach (TraceEvent e in log.Events)
    {
        if (e is GCStartTraceData)
            gcs++;
        if (e is not GCAllocationTickTraceData tick)
            continue;
        long amount = tick.AllocationAmount64 > 0 ? tick.AllocationAmount64 : tick.AllocationAmount;
        total += amount;
        string type = tick.TypeName ?? "?";

        // Our frames only, innermost first: they say which of our code asked for the memory.
        List<string> ours = [];
        for (TraceCallStack? s = e.CallStack(); s is not null; s = s.Caller)
        {
            string method = s.CodeAddress.FullMethodName ?? "";
            if (
                method.StartsWith("MicroVM.", StringComparison.Ordinal)
                || method.StartsWith("Program", StringComparison.Ordinal)
            )
                ours.Add(method);
        }
        string frame = ours.Count > 0 ? ours[0] : "(no MicroVM frame)";
        Add(byType, type, amount);
        Add(byFrame, frame, amount);
        Add(byTypeAndFrames, $"{type, -40} {string.Join(" <- ", ours.Take(3))}", amount);
    }
}
File.Delete(etlx);

Console.WriteLine(
    string.Create(
        CultureInfo.InvariantCulture,
        $"Sampled allocations: {total / 1048576.0:N1} MB, GCs: {gcs}"
    )
);
Print("by type", byType);
Print("by first MicroVM frame", byFrame);
Print("by type and MicroVM frames", byTypeAndFrames);
return 0;

static void Add(Dictionary<string, long> totals, string key, long amount) =>
    totals[key] = totals.GetValueOrDefault(key) + amount;

void Print(string title, Dictionary<string, long> totals)
{
    Console.WriteLine();
    Console.WriteLine("== " + title);
    foreach ((string key, long bytes) in totals.OrderByDescending(x => x.Value).Take(top))
        Console.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0, 8:N1} MB  {key}")
        );
}
