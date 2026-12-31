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
        await using IVmProcess process = await app.StartProcessAsync(["cat"], ct);
        Assert.Equal(3, await process.WaitForExitAsync(ct));
        await using VmConnection connection = await app.ConnectAsync(80, ct);
        Assert.Equal(-1, connection.ReadByte());
        // This project sees internals too, so the compiler doesn't prove that an app could write the fake.
        Assert.All([typeof(ExecResult), typeof(VmConnection), typeof(PortForward)], t =>
            Assert.NotEmpty(t.GetConstructors())
        );
    }

#pragma warning disable xUnit1051 // calls without a token are what the next one tests
    /// <summary>The short forms reach the interface's one method, whatever the call leaves out.</summary>
    [Fact]
    public async Task ACommandNeedsNeitherOptionsNorAToken()
    {
        await using FakeLinuxVm vm = new();
        using CancellationTokenSource source = new();
        ExecOptions asApp = new() { User = "app" };
        ExecResult[] results =
        [
            await vm.ExecAsync(["make"]),
            await vm.ExecAsync(["make"], source.Token),
            await vm.ExecAsync(["make"], asApp),
            await vm.ExecAsync(["make"], new() { User = "app" }),
            await vm.ExecAsync(["make"], asApp, source.Token),
        ];
        Assert.Equal(
            ["make", "make", "make as app", "make as app", "make as app"],
            results.Select(r => r.StandardOutput)
        );
        await using IVmProcess process = await vm.StartProcessAsync(["cat"]);
        Assert.Equal(4, await vm.RunInteractiveAsync(["sh"], source.Token));

        await source.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            vm.ExecAsync(["make"], source.Token)
        );
    }

    /// <summary>The limit of ReadFileAsync works on any implementation, and leaves the token forms as they were.</summary>
    [Fact]
    public async Task ReadingAFileCanHaveALimit()
    {
        await using FakeLinuxVm vm = new() { File = [1, 2, 3] };
        using CancellationTokenSource source = new();
        Assert.Equal([1, 2, 3], await vm.ReadFileAsync("/x", maxBytes: 3));
        Assert.Equal([1, 2, 3], await vm.ReadFileAsync("/x", 3, source.Token));
        Assert.Equal([1, 2, 3], await vm.ReadFileAsync("/x"));
        Assert.Equal([1, 2, 3], await vm.ReadFileAsync("/x", default)); // still compiles
        await Assert.ThrowsAsync<LinuxVmException>(() => vm.ReadFileAsync("/x", maxBytes: 2));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            vm.ReadFileAsync("/x", maxBytes: -1)
        );
    }
#pragma warning restore xUnit1051

    private sealed class FakeLinuxVm : ILinuxVm
    {
        public VmState State => VmState.Running;
        public IReadOnlyList<PortForward> Ports => [new(HostPort: 8080, GuestPort: 80)];
        public IVmProcess? MainProcess => null;
        public byte[] File { get; init; } = [];

        public Task<ExecResult> ExecAsync(
            IReadOnlyList<string> command,
            ExecOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            string user = options?.User is { } name ? $" as {name}" : "";
            return Task.FromResult(new ExecResult(0, string.Join(' ', command) + user, ""));
        }

        public Task<IVmProcess> StartProcessAsync(
            IReadOnlyList<string> command,
            ExecOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<IVmProcess>(new FakeProcess());

        public Task<int> RunInteractiveAsync(
            IReadOnlyList<string> command,
            ExecOptions? options = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(4);

        public Task<VmConnection> ConnectAsync(
            int guestPort,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new VmConnection(new MemoryStream()));

        public Task<byte[]> ReadFileAsync(
            string guestPath,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(File);

        public Task ReadFileAsync(
            string guestPath,
            Stream destination,
            CancellationToken cancellationToken = default
        ) => destination.WriteAsync(File, cancellationToken).AsTask();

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
