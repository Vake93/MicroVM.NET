using MicroVM.Tests;
using Measurement = MicroVM.Tests.MetricsRecorder.Measurement;

namespace MicroVM.VmTests;

/// <summary>The metrics a real VM's life gives. Counts are compared with before, as a fixture's VM may be running.</summary>
[Trait("Category", "Vm")]
public class MetricsTests
{
    [Fact]
    public async Task AVmsLifeIsRecorded()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        using MetricsRecorder metrics = new();
        await using LinuxVm vm = await LinuxVm.StartAsync(
            new LinuxVmOptions
            {
                Image = "alpine",
                Command = ["sleep", "1000"],
                MemoryMb = 256,
            },
            ct
        );

        Measurement start = Assert.Single(metrics.Of("microvm.vm.start.duration"));
        Assert.Equal("docker.io/library/alpine", start.Tags["container.image.name"]);
        Assert.False(start.Tags.ContainsKey("error.type"));
        IReadOnlyList<Measurement> phases = metrics.Of("microvm.vm.start.phase.duration");
        Assert.Equal(
            ["image", "create", "boot", "main_process"],
            phases.Select(p => p.Tags["microvm.vm.start.phase"])
        );
        Assert.InRange(phases.Sum(p => p.Value), start.Value * 0.9, start.Value);
        double activeVms = metrics.Observe("microvm.vm.active");
        double activeMemory = metrics.Observe("microvm.vm.memory.limit");
        double activeExecs = metrics.Observe("microvm.exec.active");

        await vm.ExecAsync(["sh", "-c", "sleep 0.2; exit 3"], ct);
        await using (
            await vm.StartProcessAsync(new ExecOptions { Command = ["sleep", "1000"] }, ct)
        )
            Assert.Equal(activeExecs + 1, metrics.Observe("microvm.exec.active"));
        await Assert.ThrowsAsync<ProcessStartException>(() =>
            vm.ExecAsync(["no-such-command"], ct)
        );
        Assert.Equal(activeExecs, metrics.Observe("microvm.exec.active"));
        IReadOnlyList<Measurement> execs = metrics.Of("microvm.exec.duration");
        Assert.Equal(3, execs.Count);
        Assert.Equal(3, execs[0].Tags["process.exit.code"]);
        Assert.InRange(execs[0].Value, 0.2, 10);
        Assert.Equal("killed", execs[1].Tags["error.type"]);
        Assert.Equal("MicroVM.ProcessStartException", execs[2].Tags["error.type"]);

        await vm.StopAsync(cancellationToken: ct);
        Assert.Equal(
            "requested",
            Assert.Single(metrics.Of("microvm.vm.stops")).Tags["microvm.vm.stop.reason"]
        );
        Assert.Equal(activeVms - 1, metrics.Observe("microvm.vm.active"));
        Assert.Equal(activeMemory - 256L * 1024 * 1024, metrics.Observe("microvm.vm.memory.limit"));
    }

    [Fact]
    public async Task ACrashIsAnUnexpectedStop()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(3));
        using MetricsRecorder metrics = new();
        await using (
            LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", StartMainProcess = false },
                ct
            )
        )
            await Assert.ThrowsAsync<VmFailedException>(() =>
                vm.ExecAsync(["sh", "-c", "echo c > /proc/sysrq-trigger; sleep 30"], ct)
            );

        Assert.Equal(
            "unexpected",
            Assert.Single(metrics.Of("microvm.vm.stops")).Tags["microvm.vm.stop.reason"]
        );
        Assert.Equal(
            "MicroVM.VmFailedException",
            Assert.Single(metrics.Of("microvm.exec.duration")).Tags["error.type"]
        );
    }

    [Fact]
    public async Task AnImageThatCantBeFoundIsAFailedStart()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = VmTest.Timeout(TimeSpan.FromMinutes(1));
        using MetricsRecorder metrics = new();
        string missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.tar");
        await Assert.ThrowsAsync<ImageException>(() =>
            LinuxVm.StartAsync(new LinuxVmOptions { Image = ImageRef.FromArchive(missing) }, ct)
        );
        Measurement start = Assert.Single(metrics.Of("microvm.vm.start.duration"));
        Assert.Equal("MicroVM.ImageException", start.Tags["error.type"]);
        Assert.Empty(metrics.Of("microvm.vm.stops"));
    }
}
