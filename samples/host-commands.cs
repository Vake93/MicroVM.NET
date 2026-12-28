#:project ../src/MicroVM/MicroVM.csproj
// A script in a VM without a network runs functions of this app as commands: it gets data, asks you for approval and
// hands in its result. The script here is fixed. It could as well be one that an AI wrote: it reaches these four
// functions of your machine, and nothing else.
//
//   dotnet run samples/host-commands.cs
//
// Keeps mistakes off your machine; it is not a sandbox for code you don't trust.

using MicroVM;

const string Script = """
    import csv, io, subprocess

    def host(*command, text=None):
        return subprocess.run(command, input=text, capture_output=True, text=True)

    print(host("order", "--help").stdout)
    report = []
    for row in csv.DictReader(io.StringIO(host("stock").stdout)):
        missing = int(row["wanted"]) - int(row["left"])
        if missing <= 0:
            continue
        if host("approve", f"Order {missing} x {row['item']}?").returncode != 0:
            report.append(f"{row['item']}: not approved")
            continue
        result = host("order", row["item"], str(missing))
        report.append(f"{row['item']}: {(result.stdout or result.stderr).strip()}")
    host("save-report", text="\n".join(report))
    """;

string? report = null;

HostCommandCollection commands = new()
{
    // What a function returns as text is the command's output ...
    {
        "stock",
        "Prints the stock as CSV.",
        (_, _) => Task.FromResult("item,left,wanted\nbolts,20,50\nnuts,90,50\ngears,1,900\n")
    },
    // ... and a number is its exit code.
    {
        "approve",
        "Asks a person. Usage: approve QUESTION. Exits with 0 for yes.",
        (call, _) => Task.FromResult(Ask(call) ? 0 : 1)
    },
    { "order", "Orders items. Usage: order ITEM COUNT", OrderAsync },
    {
        "save-report",
        "Saves the text on standard input.",
        async (call, ct) =>
        {
            report = await call.ReadInputAsync(ct);
        }
    },
};

// An AI agent would get this in its prompt.
Console.WriteLine("The script can use:");
foreach (HostCommand command in commands)
    Console.WriteLine($"  {command.Name, -12} {command.Description}");

await using LinuxVm vm = await LinuxVm.StartAsync(
    new()
    {
        Image = "python:3-alpine",
        StartMainProcess = false,
        Network = null,
        HostCommands = commands,
    }
);
ExecResult python = await vm.ExecAsync(["python3", "-c", Script]);
Console.Write(GuestText.Clean(python.StandardOutput + python.StandardError));
Console.WriteLine($"Report:\n{GuestText.Clean(report ?? "none")}");
return python.ExitCode;

// The arguments come from the guest, so they are checked like those of a web request. The script sees the message.
static async Task<string> OrderAsync(IHostCommandCall call, CancellationToken ct)
{
    if (call.Arguments is not [string item, string text] || !int.TryParse(text, out int count))
        throw new HostCommandException("Usage: order ITEM COUNT", exitCode: 2);
    if (count is < 1 or > 100)
        throw new HostCommandException($"{count} is too many: at most 100 at once.");
    await Task.Delay(200, ct); // the call to the shop
    return $"ordered {count} {item}";
}

static bool Ask(IHostCommandCall call)
{
    Console.Write($"The script asks: {GuestText.Clean(string.Join(' ', call.Arguments))} [y/N] ");
    return Console.ReadLine() is "y" or "Y";
}
