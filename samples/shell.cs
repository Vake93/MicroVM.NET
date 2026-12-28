#:project ../src/MicroVM/MicroVM.csproj
// Boots a Docker image in a VM and opens a shell in it, like `docker run -it`.
//
//   dotnet run samples/shell.cs -- alpine                  sh in alpine
//   dotnet run samples/shell.cs -- debian -- bash          another command
//   dotnet run samples/shell.cs -- --archive image.tar     an image from a `docker save` file
//   dotnet run samples/shell.cs -- --disk 50 debian        room for 50 GB of files (0 = keep them in memory)
//
// What you write in the VM goes to a temporary disk, a file on this machine that is deleted at the end, so it can be
// more than fits in the VM's memory. The file takes up only the space that was written.
//
// Options: --memory MB, --cpus N, --disk GB (default 10), --runtime DIR (where openvmm, the kernel and the agent are),
// --kernel-arg ARG (repeatable, for debugging, e.g. loglevel=7).
// In a terminal, everything you type goes to the guest, Ctrl+C included. `exit` or Ctrl+D stops the VM.

using System.Globalization;
using MicroVM;

if (Parse(args) is not var (options, diskGb, command))
{
    Console.Error.WriteLine(
        "usage: shell [--memory MB] [--cpus N] [--disk GB] [--runtime DIR] [--kernel-arg ARG]... <image> | --archive <file> [-- command args...]"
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
    // Declared first, so it is disposed after the VM.
    await using TempDisk? disk =
        diskGb == 0
            ? null
            : await TempDisk.CreateAsync(diskGb * (1L << 30), cancellationToken: stop.Token);
    await using LinuxVm vm = await LinuxVm.StartAsync(options with { TempDisk = disk }, stop.Token);
    return await vm.RunInteractiveAsync(command, stop.Token);
}
catch (VmFailedException e)
{
    Console.Error.WriteLine($"error: {e.Message}\n--- console ---\n{e.CleanConsoleTail}");
    return 1;
}
catch (ProcessStartException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    return e.ExitCode; // as `docker run` does: 127 for a command that is not in the image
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

// The VM's options, the size of its disk and the command to run; null when the arguments are wrong.
static (LinuxVmOptions Options, int DiskGb, List<string> Command)? Parse(string[] args)
{
    Queue<string> rest = new(args);
    ImageRef? image = null;
    int memory = 512;
    int cpus = 1;
    int diskGb = 10;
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
                case "--disk":
                    diskGb = int.Parse(rest.Dequeue(), CultureInfo.InvariantCulture);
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
        StartMainProcess = false, // no main process: the VM runs until the shell ends
        MemoryMb = memory,
        Cpus = cpus,
        RuntimeDirectory = runtime,
        KernelArguments = kernelArgs,
    };
    return (options, diskGb, command);
}
