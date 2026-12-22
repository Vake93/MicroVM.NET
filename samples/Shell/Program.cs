// Boots a Docker image in a VM and connects this console to its shell.
//   Shell [--memory MB] [--cpus N] <image>          e.g. Shell alpine
//   Shell [--memory MB] [--cpus N] --archive <file>  a `docker save` file
// Debugging options:
//   --runtime DIR          openvmm.exe, vmlinux and init from DIR
//   --kernel-arg ARG       extra kernel argument, e.g. loglevel=7 (repeatable)
//   --rootfs initramfs     boot the image from the initramfs (M1) instead of the EROFS disk
// Ctrl+] quits. Everything else, including Ctrl+C, goes to the guest.
using System.Globalization;
using System.Text;
using MicroVM;
using MicroVM.Images;

int memory = 512;
int cpus = 1;
string? image = null;
bool archive = false;
string? runtime = null;
List<string> kernelArgs = [];
RootfsFormat rootfs = RootfsFormat.Erofs;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--memory":
            memory = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--cpus":
            cpus = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--archive":
            archive = true;
            image = args[++i];
            break;
        case "--runtime":
            runtime = args[++i];
            break;
        case "--kernel-arg":
            kernelArgs.Add(args[++i]);
            break;
        case "--rootfs":
            rootfs = args[++i] switch
            {
                "erofs" => RootfsFormat.Erofs,
                "initramfs" => RootfsFormat.Initramfs,
                string other => throw new ArgumentException(
                    $"--rootfs is '{other}'; use erofs or initramfs."
                ),
            };
            break;
        default:
            image = args[i];
            break;
    }
}
if (image is null)
{
    Console.Error.WriteLine(
        "usage: Shell [--memory MB] [--cpus N] [--runtime DIR] [--kernel-arg ARG]... [--rootfs erofs|initramfs] <image> | --archive <docker-save.tar>"
    );
    return 2;
}

bool interactive = !Console.IsInputRedirected;
using CancellationTokenSource quit = new();
if (interactive)
    Console.TreatControlCAsInput = true;
else
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        quit.Cancel();
    };

Console.Error.WriteLine($"Starting {image}...");
ShellVm vm;
try
{
    vm = await ShellVm.StartAsync(
        new LinuxVmOptions
        {
            Image = archive ? ImageRef.FromArchive(image) : ImageRef.FromRegistry(image),
            Cpus = cpus,
            MemoryMb = memory,
            RuntimeDirectory = runtime,
            KernelArguments = kernelArgs,
            Rootfs = rootfs,
        },
        quit.Token
    );
}
catch (LinuxVmException e)
{
    Console.Error.WriteLine($"error: {e.Message}");
    if (e is VmFailedException f && f.ConsoleTail.Length > 0)
        Console.Error.WriteLine("--- console ---\n" + f.ConsoleTail);
    return 1;
}

await using (vm)
{
    Console.Error.WriteLine(interactive ? "Booted. Ctrl+] quits." : "Booted.");
    Stream stdout = Console.OpenStandardOutput();
    Lock outLock = new();
    vm.Instance.ConsoleOutput += data =>
    {
        lock (outLock)
        {
            stdout.Write(data.Span);
            stdout.Flush();
        }
    };
    // Output that arrived before the handler was attached.
    lock (outLock)
    {
        byte[] early = Encoding.UTF8.GetBytes(vm.Instance.ReadConsoleTail());
        stdout.Write(early);
        stdout.Flush();
    }

    Task input = interactive ? Task.Run(() => PumpKeys(vm, quit)) : PumpStdinAsync(vm, quit.Token);
    Task finished = await Task.WhenAny(
        input,
        vm.Instance.Halted,
        Task.Delay(Timeout.Infinite, quit.Token).ContinueWith(_ => { }, TaskScheduler.Default)
    );
    if (finished == vm.Instance.Halted)
        Console.Error.WriteLine("\nThe VM halted.");
    else
        Console.Error.WriteLine("\nShutting down...");
}
return 0;

static void PumpKeys(ShellVm vm, CancellationTokenSource quit)
{
    while (!quit.IsCancellationRequested)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (
            key.Key == ConsoleKey.Oem6 && key.Modifiers.HasFlag(ConsoleModifiers.Control)
            || key.KeyChar == '\x1d'
        )
        {
            quit.Cancel();
            return;
        }
        byte[] bytes = key.Key switch
        {
            ConsoleKey.Enter => "\r"u8.ToArray(),
            ConsoleKey.UpArrow => "\x1b[A"u8.ToArray(),
            ConsoleKey.DownArrow => "\x1b[B"u8.ToArray(),
            ConsoleKey.RightArrow => "\x1b[C"u8.ToArray(),
            ConsoleKey.LeftArrow => "\x1b[D"u8.ToArray(),
            ConsoleKey.Backspace => "\x7f"u8.ToArray(),
            _ when key.KeyChar != '\0' => Encoding.UTF8.GetBytes(key.KeyChar.ToString()),
            _ => [],
        };
        if (bytes.Length > 0)
            vm.Instance.WriteConsoleAsync(bytes, quit.Token).GetAwaiter().GetResult();
    }
}

static async Task PumpStdinAsync(ShellVm vm, CancellationToken ct)
{
    await using Stream stdin = Console.OpenStandardInput();
    byte[] buf = new byte[4096];
    int n;
    while ((n = await stdin.ReadAsync(buf, ct)) > 0)
    {
        // A pipe sends "\n" (or "\r\n" from Windows); a terminal sends "\r" for Enter.
        string text = Encoding
            .UTF8.GetString(buf, 0, n)
            .Replace("\r\n", "\r", StringComparison.Ordinal)
            .Replace('\n', '\r');
        await vm.Instance.WriteConsoleAsync(Encoding.UTF8.GetBytes(text), ct);
    }
    // Keep running after stdin ends; the caller stops us by killing the process or Ctrl+C.
    await Task.Delay(Timeout.Infinite, ct);
}
