using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Google.Protobuf.WellKnownTypes;
using Grpc.Net.Client;
using Vmservice;

namespace M0.Spike;

/// <summary>One openvmm process, its gRPC client and its COM1 console.</summary>
sealed class OpenVmmHost : IAsyncDisposable
{
    readonly Process _process;
    readonly GrpcChannel _channel;
    readonly StringBuilder _stderr;
    Task? _waitVm;

    public string Directory { get; }
    public VM.VMClient Client { get; }
    SerialConsole? _console;
    public SerialConsole Console =>
        _console ?? throw new InvalidOperationException("The serial console is not connected yet.");
    public Task Halted { get; private set; } = Task.CompletedTask;
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;
    public string Stderr
    {
        get
        {
            lock (_stderr)
                return _stderr.ToString();
        }
    }

    public string Path(string name) => System.IO.Path.Combine(Directory, name);

    OpenVmmHost(string directory, Process process, GrpcChannel channel, StringBuilder stderr)
    {
        Directory = directory;
        _process = process;
        _channel = channel;
        _stderr = stderr;
        Client = new VM.VMClient(channel);
    }

    public static async Task<OpenVmmHost> StartAsync(string exe, string name, CancellationToken ct)
    {
        var dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "s",
            name
        );
        if (System.IO.Directory.Exists(dir))
            System.IO.Directory.Delete(dir, recursive: true);
        System.IO.Directory.CreateDirectory(dir);
        var mgmt = System.IO.Path.Combine(dir, "m.sock");

        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--rpc");
        psi.ArgumentList.Add($"path={mgmt},transport=grpc");
        var stderr = new StringBuilder();
        var p = Process.Start(psi) ?? throw new InvalidOperationException("openvmm did not start");
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (stderr)
                    stderr.AppendLine(e.Data);
        };
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                lock (stderr)
                    stderr.AppendLine("[out] " + e.Data);
        };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();

        var channel = GrpcChannel.ForAddress(
            "http://localhost",
            new GrpcChannelOptions
            {
                HttpHandler = new SocketsHttpHandler
                {
                    ConnectCallback = async (_, token) =>
                    {
                        var s = new Socket(
                            AddressFamily.Unix,
                            SocketType.Stream,
                            ProtocolType.Unspecified
                        );
                        try
                        {
                            await s.ConnectAsync(new UnixDomainSocketEndPoint(mgmt), token);
                        }
                        catch
                        {
                            s.Dispose();
                            throw;
                        }
                        return new NetworkStream(s, ownsSocket: true);
                    },
                },
            }
        );
        var host = new OpenVmmHost(dir, p, channel, stderr);

        // Retry until the server answers or the process exits.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (p.HasExited)
                throw new InvalidOperationException(
                    $"openvmm exited with {p.ExitCode}:\n{host.Stderr}"
                );
            try
            {
                await host.Client.CapabilitiesVMAsync(
                    new Empty(),
                    deadline: DateTime.UtcNow.AddSeconds(2),
                    cancellationToken: ct
                );
                return host;
            }
            catch (Grpc.Core.RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.Unavailable)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    public VMConfig BaseConfig(string kernel, string initrd, string cmdline) =>
        new()
        {
            DirectBoot = new()
            {
                KernelPath = kernel,
                InitrdPath = initrd,
                KernelCmdline = cmdline,
            },
            MemoryConfig = new() { MemoryMb = 512 },
            ProcessorConfig = new() { ProcessorCount = 2 },
            SerialConfig = new()
            {
                Ports =
                {
                    new SerialConfig.Types.Config { Port = 0, SocketPath = Path("c.sock") },
                },
            },
            GuestPowerActions = new()
            {
                Shutdown = VMConfig.Types.GuestPowerAction.Halt,
                Reset = VMConfig.Types.GuestPowerAction.Halt,
                Crash = VMConfig.Types.GuestPowerAction.Halt,
                Watchdog = VMConfig.Types.GuestPowerAction.Halt,
            },
            DisableVmbus = true,
            Pcie = new()
            {
                RootComplexes =
                {
                    new PcieRootComplex
                    {
                        Name = "rc0",
                        StartBus = 0,
                        EndBus = 255,
                        LowMmio = 64UL << 20,
                        HighMmio = 1UL << 30,
                    },
                },
            },
        };

    public static PciePort Port(string name, VirtioDevice device) =>
        new()
        {
            Name = name,
            Attached = new() { Device = new() { Virtio = device } },
        };

    /// <summary>Connect to COM1. Call after CreateVM and before ResumeVM.</summary>
    public async Task ConnectConsoleAsync(CancellationToken ct)
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await s.ConnectAsync(new UnixDomainSocketEndPoint(Path("c.sock")), ct);
        _console = new SerialConsole(new NetworkStream(s, ownsSocket: true), Path("console.txt"));
    }

    /// <summary>Call WaitVM in the background. Halted completes when it returns or the process exits.</summary>
    public void StartWaitVm()
    {
        _waitVm = Client.WaitVMAsync(new Empty()).ResponseAsync;
        Halted = Task.WhenAny(_waitVm, _process.WaitForExitAsync());
    }

    public async Task ShutdownAsync(CancellationToken ct)
    {
        await Client.TeardownVMAsync(new Empty(), cancellationToken: ct);
        try
        {
            await Client.QuitAsync(new Empty(), cancellationToken: ct);
        }
        catch (Grpc.Core.RpcException)
        { /* the server may drop the connection as it quits */
        }
        await _process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _console?.Dispose();
        _channel.Dispose();
        _process.Dispose();
        File.WriteAllText(Path("openvmm-stderr.txt"), Stderr);
    }
}

/// <summary>Reads COM1 into a buffer and a file; lets the caller type into it.</summary>
sealed class SerialConsole : IDisposable
{
    readonly Stream _stream;
    readonly StringBuilder _all = new();
    readonly FileStream _log;
    readonly Task _reader;
    int _searchFrom;
    TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SerialConsole(Stream stream, string logPath)
    {
        _stream = stream;
        _log = File.Create(logPath);
        _reader = Task.Run(ReadLoop);
    }

    async Task ReadLoop()
    {
        var buf = new byte[4096];
        try
        {
            int n;
            while ((n = await _stream.ReadAsync(buf)) > 0)
            {
                _log.Write(buf, 0, n);
                _log.Flush();
                lock (_all)
                {
                    _all.Append(Encoding.UTF8.GetString(buf, 0, n));
                    _changed.TrySetResult();
                    _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Wait for text after the previous match.</summary>
    public async Task WaitForAsync(string text, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_all)
            {
                var idx = _all.ToString().IndexOf(text, _searchFrom, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    _searchFrom = idx + text.Length;
                    return;
                }
                changed = _changed.Task;
            }
            if (_reader.IsCompleted)
                throw new IOException($"console closed before '{text}'\n{Tail(2000)}");
            await Task.WhenAny(changed, _reader).WaitAsync(ct);
        }
    }

    public async Task SendAsync(string text, CancellationToken ct)
    {
        await _stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await _stream.FlushAsync(ct);
    }

    public string Tail(int chars)
    {
        lock (_all)
        {
            var s = _all.ToString();
            return s.Length <= chars ? s : s[^chars..];
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        try
        {
            _reader.Wait(1000);
        }
        catch { }
        _log.Dispose();
    }
}
