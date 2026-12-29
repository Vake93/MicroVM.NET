namespace MicroVM.UnitTests;

/// <summary>How much unread process output is held, counted in bytes rather than chunks.</summary>
public class OutputStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ManySmallChunksFitWithoutAReader()
    {
        await using OutputStream s = new(dropWhenFull: false);
        for (int i = 0; i < 10_000; i++)
        {
            ValueTask write = s.WriteChunkAsync(new byte[] { (byte)i }, Ct);
            Assert.True(write.IsCompleted, $"The writer waited at chunk {i}.");
            await write;
        }
        s.Complete();
        using MemoryStream all = new();
        await s.CopyToAsync(all, Ct);
        Assert.Equal(10_000, all.Length);
    }

    [Fact]
    public async Task AWriterWaitsWhileFullAndGoesOnAfterARead()
    {
        await using OutputStream s = new(dropWhenFull: false);
        int written = 0;
        Task writer = Task.Run(
            async () =>
            {
                for (int i = 0; i < 100; i++, Interlocked.Increment(ref written))
                    await s.WriteChunkAsync(new byte[64 * 1024], Ct);
                s.Complete();
            },
            Ct
        );
        while (Volatile.Read(ref written) == 0)
            await Task.Delay(10, Ct);
        await Task.Delay(200, Ct); // it would write far more by then
        Assert.InRange(Volatile.Read(ref written), 1, 17); // about 1 MiB
        using MemoryStream all = new();
        await s.CopyToAsync(all, Ct);
        await writer;
        Assert.Equal(100 * 64 * 1024, all.Length);
    }

    [Fact]
    public async Task DisposingTheReaderReleasesAWaitingWriter()
    {
        OutputStream s = new(dropWhenFull: false);
        while (true)
        {
            ValueTask write = s.WriteChunkAsync(new byte[64 * 1024], Ct);
            if (write.IsCompleted)
            {
                await write;
                continue;
            }
            await s.DisposeAsync();
            await write.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            break;
        }
    }

    [Fact]
    public async Task WhenDroppingTheWriterNeverWaits()
    {
        await using OutputStream s = new(dropWhenFull: true);
        for (int i = 0; i < 100; i++)
            Assert.True(s.WriteChunkAsync(new byte[64 * 1024], Ct).IsCompleted);
        s.Complete();
        using MemoryStream all = new();
        await s.CopyToAsync(all, Ct);
        Assert.InRange(all.Length, 1, OutputStream.Capacity + 64 * 1024);
    }

    [Fact]
    public async Task ACharacterSplitBetweenChunksSurvives()
    {
        const string Text = "aü🙂";
        byte[] bytes = Encoding.UTF8.GetBytes(Text);
        await using OutputStream s = new(dropWhenFull: false);
        foreach (byte b in bytes)
            await s.WriteChunkAsync(new byte[] { b }, Ct);
        s.Complete();
        using CancellationTokenSource tooBig = new();
        Assert.Equal(Text, await s.ReadTextAsync(bytes.Length, "standard output", tooBig));
    }

    [Fact]
    public async Task AChunkIsReusedOnlyOnceAllOfItWasRead()
    {
        List<byte[]> reused = [];
        await using OutputStream s = new(dropWhenFull: false, reused.Add);
        byte[] chunk = [1, 2, 3];
        await s.WriteChunkAsync(chunk, Ct);
        s.Complete();
        byte[] buffer = new byte[2];
        Assert.Equal(2, await s.ReadAsync(buffer, Ct));
        Assert.Empty(reused);
        Assert.Equal(1, await s.ReadAsync(buffer, Ct));
        Assert.Same(chunk, Assert.Single(reused));
        Assert.Equal(0, await s.ReadAsync(buffer, Ct));
        Assert.Single(reused);
    }
}
