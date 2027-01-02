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
        byte[] chunk = new byte[64 * 1024];
        int written = 0;
        Task write;
        while ((write = s.WriteChunkAsync(chunk, Ct).AsTask()).IsCompleted)
            Assert.InRange(++written, 1, 17); // about 1 MiB

        Assert.Equal(chunk.Length, (await s.ReadChunkAsync(Ct)).Length);
        await write.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        s.Complete();
        using MemoryStream rest = new();
        await s.CopyToAsync(rest, Ct);
        Assert.Equal(written * chunk.Length, rest.Length); // one was read, and one more written
    }

    /// <summary>The guest may be gone before the app has read it. Still not without a limit.</summary>
    [Fact]
    public async Task AWriterHasMoreRoomOnceTheVmIsStopping()
    {
        const int Chunk = 64 * 1024;
        await using OutputStream s = new(dropWhenFull: false);
        int written = 0;
        Task write;
        while ((write = s.WriteChunkAsync(new byte[Chunk], Ct).AsTask()).IsCompleted)
            written++;
        s.VmIsStopping();
        await write.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        written++;
        while ((write = s.WriteChunkAsync(new byte[Chunk], Ct).AsTask()).IsCompleted)
            written++;
        Assert.InRange(written * Chunk, 15 << 20, 17 << 20);

        await s.DisposeAsync();
        await write.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task DisposingTheReaderReleasesAWaitingWriter()
    {
        OutputStream s = new(dropWhenFull: false);
        int written = 0;
        Task write;
        while ((write = s.WriteChunkAsync(new byte[64 * 1024], Ct).AsTask()).IsCompleted)
            Assert.InRange(++written, 1, 17); // about 1 MiB
        await s.DisposeAsync();
        await write.WaitAsync(TimeSpan.FromSeconds(10), Ct);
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

    /// <summary>A main process that nobody reads would otherwise cost an allocation for each chunk it writes.</summary>
    [Fact]
    public async Task ADroppedChunkIsReused()
    {
        List<byte[]> reused = [];
        await using OutputStream s = new(dropWhenFull: true, reused.Add);
        await s.WriteChunkAsync(new byte[OutputStream.Capacity], Ct);
        Assert.Empty(reused);
        byte[] dropped = new byte[1];
        await s.WriteChunkAsync(dropped, Ct);
        Assert.Same(dropped, Assert.Single(reused));
    }
}
