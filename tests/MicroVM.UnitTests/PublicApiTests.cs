using System.Reflection;

namespace MicroVM.UnitTests;

/// <summary>Promises about the public API as a whole.</summary>
public class PublicApiTests
{
    /// <summary>A class that apps can derive from can't get new abstract members, or change its virtual ones.</summary>
    [Fact]
    public void ClassesAreSealed()
    {
        IEnumerable<string> open = typeof(LinuxVm)
            .Assembly.GetExportedTypes()
            .Where(t => t.IsClass && !t.IsSealed)
            .Select(t => t.Name);
        Assert.Equal([nameof(LinuxVmException)], open); // the base of the others
    }

    [Fact]
    public void CancellationTokensAreNamedAsInDotNet()
    {
        const BindingFlags All =
            BindingFlags.Public
            | BindingFlags.Instance
            | BindingFlags.Static
            | BindingFlags.DeclaredOnly;
        IEnumerable<string?> names = typeof(LinuxVm)
            .Assembly.GetExportedTypes()
            .Where(t => !typeof(Delegate).IsAssignableFrom(t))
            .SelectMany(t => t.GetMethods(All))
            .SelectMany(m => m.GetParameters())
            .Where(p => p.ParameterType == typeof(CancellationToken))
            .Select(p => p.Name)
            .Distinct();
        Assert.Equal(["cancellationToken"], names);
    }

    /// <summary>With nothing but public members, as an app's own tests would.</summary>
    [Fact]
    public async Task AnAppCanFakeAVm()
    {
        await using FakeLinuxVm vm = new();
        ILinuxVm app = vm;
        CancellationToken ct = TestContext.Current.CancellationToken;
        ExecResult result = await app.ExecAsync(["lint", "a.cs"], ct);
        Assert.Equal((0, "lint a.cs"), (result.ExitCode, result.StandardOutput));
        await using IVmProcess process = await app.StartProcessAsync(
            new() { Command = ["cat"] },
            ct
        );
        Assert.Equal(3, await process.WaitForExitAsync(ct));
        await using VmConnection connection = await app.ConnectAsync(80, ct);
        Assert.Equal(-1, connection.ReadByte());
    }

    private sealed class FakeLinuxVm : ILinuxVm
    {
        public VmState State => VmState.Running;
        public IReadOnlyList<PortForward> Ports => [new(HostPort: 8080, GuestPort: 80)];
        public IVmProcess? MainProcess => null;

        public Task<ExecResult> ExecAsync(
            IReadOnlyList<string> command,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new ExecResult(0, string.Join(' ', command), ""));

        public Task<ExecResult> ExecAsync(
            ExecOptions options,
            CancellationToken cancellationToken = default
        ) => ExecAsync(options.Command, cancellationToken);

        public Task<IVmProcess> StartProcessAsync(
            ExecOptions options,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IVmProcess>(new FakeProcess());

        public Task<int> RunInteractiveAsync(
            IReadOnlyList<string> command,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<int> RunInteractiveAsync(
            ExecOptions options,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<VmConnection> ConnectAsync(
            int guestPort,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new VmConnection(new MemoryStream()));

        public Task<byte[]> ReadFileAsync(
            string guestPath,
            CancellationToken cancellationToken = default
        ) => throw new FileNotFoundException("It doesn't exist.", guestPath);

        public Task ReadFileAsync(
            string guestPath,
            Stream destination,
            CancellationToken cancellationToken = default
        ) => throw new FileNotFoundException("It doesn't exist.", guestPath);

        public Task WriteFileAsync(
            string guestPath,
            ReadOnlyMemory<byte> content,
            GuestFileOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task WriteFileAsync(
            string guestPath,
            Stream content,
            GuestFileOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task StopAsync(
            TimeSpan? gracePeriod = null,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeProcess : IVmProcess
    {
        public Stream StandardInput => Stream.Null;
        public Stream StandardOutput => Stream.Null;
        public Stream StandardError => Stream.Null;

        public Task SignalAsync(int signal, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ResizeTerminalAsync(
            TerminalSize size,
            CancellationToken cancellationToken = default
        ) => Task.CompletedTask;

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(3);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
