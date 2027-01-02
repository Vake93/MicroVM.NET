using System.Reflection;
using MicroVM.Fakes;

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

    /// <summary>That an app can write the fake at all is proven by MicroVM.Fakes, which sees no internals.</summary>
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
        await using FakeLinuxVm vm = new() { File = new byte[] { 1, 2, 3 } };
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
}
