namespace MicroVM.UnitTests;

public class UnobservedFaultsTests
{
    /// <summary>The tests that use the helper expect no report, which proves nothing if it never sees one.</summary>
    [Fact]
    public async Task AnAbandonedFaultIsReported()
    {
        string message = $"abandoned {Guid.NewGuid()}";
        Assert.True(await UnobservedFaults.ReportedAsync(message, () =>
            {
                _ = Task.FromException(new IOException(message));
                return Task.CompletedTask;
            }));
    }
}
