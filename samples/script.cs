#:project ../src/MicroVM/MicroVM.csproj
// Runs a Python script in a throwaway Linux VM, away from your files and the network: the script's folder is
// shared read-only, only the output folder is writable, the VM has no network device, and the script gets 60 s.
//
//   dotnet run samples/script.cs -- samples/scripts/word-count.py
//   dotnet run samples/script.cs -- my-script.py --out results
//
// In the VM the script runs from /script, and writes to /out (the output folder, ./out by default).
// Keeps mistakes off your machine; it is not a sandbox for code you don't trust.

using MicroVM;

if (args.Length is not (1 or 3) || args.Length == 3 && args[1] != "--out")
{
    Console.Error.WriteLine("usage: script <file.py> [--out DIR]");
    return 2;
}
string script = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args.Length == 3 ? args[2] : "out");
Directory.CreateDirectory(output);

LinuxVmOptions options = new()
{
    Image = "python:3-alpine",
    Command = ["python3", "/script/" + Path.GetFileName(script)],
    WorkingDirectory = "/out",
    Shares =
    {
        new Share(Path.GetDirectoryName(script) ?? ".", "/script") { ReadOnly = true },
        new Share(output, "/out"),
    },
    Network = null, // no network device at all
};

await using LinuxVm vm = await LinuxVm.StartAsync(options);

// From here, so a first run that downloads the image doesn't use up the script's time.
using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
IVmProcess python = vm.MainProcess ?? throw new InvalidOperationException("No main process.");
Task stdout = python.StandardOutput.CopyToAsync(Console.OpenStandardOutput());
Task stderr = python.StandardError.CopyToAsync(Console.OpenStandardError());
try
{
    int exitCode = await python.WaitForExitAsync(timeout.Token);
    await Task.WhenAll(stdout, stderr);
    Console.Error.WriteLine($"Exit code {exitCode}. Output is in {output}");
    return exitCode;
}
catch (OperationCanceledException) when (timeout.IsCancellationRequested)
{
    Console.Error.WriteLine("The script ran out of time; stopping the VM.");
    await vm.StopAsync(TimeSpan.Zero, CancellationToken.None);
    return 124;
}
