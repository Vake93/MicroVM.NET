namespace MicroVM.Tests;

/// <summary>
/// Wraps the host's connections to the agent, so that what goes over them is split at odd places. Some are also lost, if
/// wanted. Counts those that the host hasn't closed.
/// </summary>
internal sealed class ChaosConnections(int seed, bool loseSome)
{
    private int _opened;
    private int _open;
    private int _lost;

    public int Lost => Volatile.Read(ref _lost);

    /// <summary>Not closed yet.</summary>
    public int Open => Volatile.Read(ref _open);

    public Stream Wrap(Stream inner)
    {
        Interlocked.Increment(ref _open);
        Random random = new(unchecked(seed * 7919 + Interlocked.Increment(ref _opened)));
        // In the first frames, in a later small call on the same connection or among a lot of data.
        long untilLost =
            loseSome && random.Next(4) == 0
                ? random.Next(random.GetItems([100, 5_000, 1_000_000], 1)[0])
                : long.MaxValue;
        return new ChaosStream(this, inner, random, untilLost);
    }

    private sealed class ChaosStream(
        ChaosConnections owner,
        Stream inner,
        Random random,
        long untilLost
    ) : Stream
    {
        private readonly Lock _lock = new(); // a read and a write can run at once
        private long _untilLost = untilLost;
        private int _disposed;

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            int size = await NextSizeAsync(buffer.Length);
            int n = await inner.ReadAsync(buffer[..size], cancellationToken);
            await CountAsync(n);
            return n;
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            while (!buffer.IsEmpty)
            {
                int size = await NextSizeAsync(buffer.Length);
                await inner.WriteAsync(buffer[..size], cancellationToken);
                await CountAsync(size);
                buffer = buffer[size..];
            }
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            inner.FlushAsync(cancellationToken);

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._open);
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>Now and then only a few bytes, which ends inside a frame's header, and lets others go first.</summary>
        private async ValueTask<int> NextSizeAsync(int most)
        {
            int size;
            lock (_lock)
                size = random.Next(10) switch
                {
                    0 => Math.Min(most, 1 + random.Next(7)),
                    1 or 2 => Math.Min(most, 1 + random.Next(5000)),
                    _ => most,
                };
            if (size < most)
                await Task.Yield();
            return size;
        }

        private async ValueTask CountAsync(int n)
        {
            long left = Interlocked.Add(ref _untilLost, -n);
            if (left >= 0)
                return;
            if (left + n >= 0)
                Interlocked.Increment(ref owner._lost);
            await inner.DisposeAsync();
        }
    }
}
