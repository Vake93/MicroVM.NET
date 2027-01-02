#:project ../src/MicroVM/MicroVM.csproj
// A script in a VM without a network runs functions of this app as commands: it gets data, orders items, which you
// approve, and hands in its result. The script here is fixed, but it could be one that an AI wrote.
//
//   dotnet run samples/host-commands.cs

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
        result = host("order", row["item"], str(missing))
        report.append(f"{row['item']}: {(result.stdout or result.stderr).strip()}")
    host("save-report", text="\n".join(report))
    """;

string? report = null;

HostCommandCollection commands = new()
{
    // The text that a function returns is the command's output.
    {
        "stock",
        "Prints the stock as CSV.",
        (_, _) => Task.FromResult("item,left,wanted\nbolts,20,50\nnuts,90,50\ngears,1,900\n")
    },
    { "order", "Orders items, if a person approves. Usage: order ITEM COUNT", OrderAsync },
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

// The script sees the message of a HostCommandException.
static async Task<string> OrderAsync(IHostCommandCall call, CancellationToken ct)
{
    if (call.Arguments is not [string item, string text] || !int.TryParse(text, out int count))
        throw new HostCommandException("Usage: order ITEM COUNT", exitCode: 2);
    if (item is not ("bolts" or "nuts" or "gears"))
        throw new HostCommandException("There is no such item.");
    if (count is < 1 or > 100)
        throw new HostCommandException($"Can't order {count}: only 1 to 100 at once.");
    Console.Write($"Order {count} {item}? [y/N] ");
    if (Console.ReadLine() is not ("y" or "Y"))
        throw new HostCommandException("not approved");
    await Task.Delay(200, ct); // the call to the shop
    return $"ordered {count} {item}";
}
