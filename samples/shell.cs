#:project ../src/MicroVM/MicroVM.csproj
// Boots a Docker image in a VM and opens a shell in it, like `docker run -it`.
//
//   dotnet run samples/shell.cs -- alpine                  sh in alpine
//   dotnet run samples/shell.cs -- debian -- bash          another command
//   dotnet run samples/shell.cs -- --archive image.tar     an image from a `docker save` file
//
// Options: --memory MB, --cpus N, --runtime DIR (where openvmm, the kernel and the agent are),
// --kernel-arg ARG (repeatable, for debugging, e.g. loglevel=7).
// In a terminal, everything you type goes to the guest, Ctrl+C included. `exit` or Ctrl+D stops the VM.

using System.Globalization;
using MicroVM;

if (Parse(args) is not var (options, command))
{
    Console.Error.WriteLine(
        "usage: shell [--memory MB] [--cpus N] [--runtime DIR] [--kernel-arg ARG]... <image> | --archive <file> [-- command args...]"
    );
    return 2;
}

// Cancels while the VM starts, and when input or output is redirected. A shell in a terminal gets Ctrl+C itself.
using CancellationTokenSource stop = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

Console.Error.WriteLine($"Starting {options.Image.Value}...");
try
{
    await using LinuxVm vm = await LinuxVm.StartAsync(options, stop.Token);
    return await vm.RunInteractiveAsync(command, stop.Token);
}
catch (VmFailedException e)
{
    Console.Error.WriteLine($"error: {e.Message}\n--- console ---\n{e.CleanConsoleTail}");
    return 1;
}
catch (Exception e) when (e is LinuxVmException or ArgumentException)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}

// The VM's options and the command to run; null when the arguments are wrong.
static (LinuxVmOptions Options, List<string> Command)? Parse(string[] args)
{
    Queue<string> rest = new(args);
    ImageRef? image = null;
    int memory = 512;
    int cpus = 1;
    string? runtime = null;
    List<string> kernelArgs = [];
    List<string> command = ["sh"];
    try
    {
        while (rest.TryDequeue(out string? arg))
        {
            switch (arg)
            {
                case "--memory":
                    memory = int.Parse(rest.Dequeue(), CultureInfo.InvariantCulture);
                    break;
                case "--cpus":
                    cpus = int.Parse(rest.Dequeue(), CultureInfo.InvariantCulture);
                    break;
                case "--runtime":
                    runtime = rest.Dequeue();
                    break;
                case "--kernel-arg":
                    kernelArgs.Add(rest.Dequeue());
                    break;
                case "--archive" when image is null:
                    image = ImageRef.FromArchive(rest.Dequeue());
                    break;
                case "--":
                    command = [.. rest];
                    rest.Clear();
                    break;
                default: // a second image: most likely a command without the -- before it
                    if (image is not null)
                        return null;
                    image = ImageRef.FromRegistry(arg);
                    break;
            }
        }
    }
    catch (Exception e)
        when (e is InvalidOperationException or FormatException or OverflowException)
    {
        return null; // a missing value, or one that is not a number
    }
    if (image is null || command.Count == 0)
        return null;

    LinuxVmOptions options = new()
    {
        Image = image,
        Command = [], // no main process: the VM runs until the shell ends
        MemoryMb = memory,
        Cpus = cpus,
        RuntimeDirectory = runtime,
        KernelArguments = kernelArgs,
    };
    return (options, command);
}
