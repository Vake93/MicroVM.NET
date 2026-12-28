using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Measurement = MicroVM.Tests.MetricsRecorder.Measurement;

namespace MicroVM.UnitTests;

/// <summary>What the library records, without a VM. MetricsTests in the VM tests checks when it does.</summary>
[Collection(nameof(MetricsTests))]
public sealed class MetricsTests : IDisposable
{
    private readonly MetricsRecorder _metrics = new();

    public void Dispose() => _metrics.Dispose();

    /// <summary>Dashboards depend on these: a change here is a breaking change (SPEC section 5).</summary>
    [Fact]
    public void NamesTypesAndUnitsAreThePublishedOnes()
    {
        RuntimeHelpers.RunClassConstructor(typeof(VmMetrics).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(ImageMetrics).TypeHandle);
        string[] actual =
        [
            .. _metrics
                .Instruments.Values.Select(i => $"{i.Name} {TypeName(i)} {i.Unit}")
                .Order(StringComparer.Ordinal),
        ];
        Assert.Equal(
            [
                "microvm.exec.active ObservableUpDownCounter {process}",
                "microvm.exec.duration Histogram s",
                "microvm.image.download.size Counter By",
                "microvm.vm.active ObservableUpDownCounter {vm}",
                "microvm.vm.memory.limit ObservableUpDownCounter By",
                "microvm.vm.start.duration Histogram s",
                "microvm.vm.start.phase.duration Histogram s",
                "microvm.vm.stops Counter {stop}",
            ],
            actual
        );

        static string TypeName(Instrument i) => i.GetType().Name.Split('`')[0];
    }

    [Fact]
    public void AStartRecordsItsImageAndEachPhase()
    {
        StartMeasurement start = new("nginx:alpine");
        start.ImageReady(converted: true);
        start.VmCreated();
        start.AgentReady();
        start.Succeeded();

        AssertTags(
            StartOnly(),
            ("container.image.name", "docker.io/library/nginx"),
            ("microvm.image.converted", true)
        );
        Assert.Equal(["image", "create", "boot", "main_process"], Phases());
        Assert.All(_metrics.Of("microvm.vm.start.phase.duration"), m =>
            Assert.False(m.Tags.ContainsKey("error.type"))
        );
    }

    [Fact]
    public void AFailedStartNamesTheErrorAndThePhase()
    {
        StartMeasurement start = new("ghcr.io/org/app@sha256:" + new string('a', 64));
        start.ImageReady(converted: false);
        start.VmCreated();
        start.Failed(new VmFailedException("no answer", ""));

        AssertTags(
            StartOnly(),
            ("container.image.name", "ghcr.io/org/app"),
            ("microvm.image.converted", false),
            ("error.type", "MicroVM.VmFailedException")
        );
        Assert.Equal(["image", "create", "boot"], Phases());
        AssertTags(
            _metrics.Of("microvm.vm.start.phase.duration")[^1],
            ("microvm.vm.start.phase", "boot"),
            ("error.type", "MicroVM.VmFailedException")
        );
    }

    [Fact]
    public void ACancelledStartHasOneErrorTypeWhicheverExceptionReportsIt()
    {
        new StartMeasurement("alpine").Failed(new TaskCanceledException());
        Assert.Equal("System.OperationCanceledException", StartOnly().Tags["error.type"]);
    }

    [Fact]
    public void AnArchivePathIsNotRecorded()
    {
        new StartMeasurement(ImageRef.FromArchive(@"C:\Users\someone\secret.tar")).Succeeded();
        Assert.False(StartOnly().Tags.ContainsKey("container.image.name"));
    }

    [Fact]
    public async Task OptionsRejectedBeforeAnyWorkAreNotAStart()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            LinuxVm.StartAsync(
                new LinuxVmOptions { Image = "alpine", Cpus = 0 },
                TestContext.Current.CancellationToken
            )
        );
        Assert.Empty(_metrics.Of("microvm.vm.start.duration"));
        Assert.Empty(_metrics.Of("microvm.vm.start.phase.duration"));
    }

    [Fact]
    public void AnExecRecordsHowItEndedOnce()
    {
        ExecMeasurement exec = new();
        Assert.Equal(1, _metrics.Observe("microvm.exec.active"));
        exec.Exited(3);
        exec.Killed();
        AssertTags(Assert.Single(_metrics.Of("microvm.exec.duration")), ("process.exit.code", 3));
        Assert.Equal(0, _metrics.Observe("microvm.exec.active"));
    }

    [Fact]
    public void AKilledExecAndAFailedOneHaveNoExitCode()
    {
        new ExecMeasurement().Killed();
        new ExecMeasurement().Failed(new InvalidOperationException());
        IReadOnlyList<Measurement> execs = _metrics.Of("microvm.exec.duration");
        Assert.Equal(2, execs.Count);
        AssertTags(execs[0], ("error.type", "killed"));
        AssertTags(execs[1], ("error.type", "System.InvalidOperationException"));
    }

    [Theory]
    [InlineData(true, "requested")]
    [InlineData(false, "unexpected")]
    public void AnActiveVmCountsUntilItsFirstEnd(bool requested, string reason)
    {
        ActiveVm vm = new(512L << 20);
        vm.End(requested: true); // it didn't start
        Assert.Empty(_metrics.Of("microvm.vm.stops"));

        vm.Begin();
        Assert.Equal(1, _metrics.Observe("microvm.vm.active"));
        Assert.Equal(512L << 20, _metrics.Observe("microvm.vm.memory.limit"));

        vm.End(requested);
        vm.End(requested: true);
        AssertTags(
            Assert.Single(_metrics.Of("microvm.vm.stops")),
            ("microvm.vm.stop.reason", reason)
        );
        Assert.Equal(0, _metrics.Observe("microvm.vm.active"));
        Assert.Equal(0, _metrics.Observe("microvm.vm.memory.limit"));
    }

    private Measurement StartOnly() => Assert.Single(_metrics.Of("microvm.vm.start.duration"));

    private IEnumerable<object?> Phases() =>
        _metrics
            .Of("microvm.vm.start.phase.duration")
            .Select(m => m.Tags["microvm.vm.start.phase"]);

    private static void AssertTags(Measurement m, params (string Name, object Value)[] expected) =>
        Assert.Equal(expected.ToDictionary(t => t.Name, t => (object?)t.Value), m.Tags);
}
