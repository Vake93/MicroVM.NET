using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using MicroVM.Agent;

namespace MicroVM.Tests;

/// <summary>
/// Wraps the host's connections to the agent, so that what goes over them is split at odd places. Some are also lost, if
/// wanted. Knows which calls that hit, and counts the connections that the host hasn't closed.
/// </summary>
internal sealed class ChaosConnections(int seed, bool loseSome)
{
    private readonly AsyncLocal<long> _call = new();
    private readonly ConcurrentDictionary<long, bool> _hit = new();
    private int _opened;
    private int _open;
    private int _lost;

    public int Lost => Volatile.Read(ref _lost);

    /// <summary>Not closed yet.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>What the current async method uses from now on, it uses for this call.</summary>
    public void StartCall(long id) => _call.Value = id;

    /// <summary>A connection that this call used was lost, in this call or in the one before it on that connection.</summary>
    public bool HasLost(long id) => _hit.ContainsKey(id);

    /// <summary>
    /// Whether a lost connection of this call can be why it failed. It can't be why a command doesn't start or a file is
    /// missing, nor why data ended too early as if that were all of it.
    /// </summary>
    public bool Explains(long id, Exception e) =>
        HasLost(id)
        && (
            e is IOException and not FileNotFoundException and not EndOfStreamException
            || e is LinuxVmException and not ProcessStartException and not VmFailedException
        );

    /// <param name="inner">The connection.</param>
    /// <param name="forHostCommand">
    /// It waits for a program in the guest, whose last argument is the id of the call that runs it. Until that has come,
    /// the connection isn't lost, as nobody could tell which call that hit.
    /// </param>
    public Stream Wrap(Stream inner, bool forHostCommand = false)
    {
        Interlocked.Increment(ref _open);
        Random random = new(unchecked(seed * 7919 + Interlocked.Increment(ref _opened)));
        // In the first frames, in a later small call on the same connection or among a lot of data.
        long untilLost =
            loseSome && random.Next(4) == 0
                ? random.Next(random.GetItems([100, 5_000, 1_000_000], 1)[0])
                : long.MaxValue;
        return new ChaosStream(this, inner, random, untilLost, forHostCommand);
    }

    private sealed class ChaosStream(
        ChaosConnections owner,
        Stream inner,
        Random random,
        long untilLost,
        bool forHostCommand
    ) : Stream
    {
        private readonly Lock _lock = new(); // a read and a write can run at once
        private long _untilLost = forHostCommand ? long.MaxValue : untilLost;
        private List<byte>? _firstFrame = forHostCommand ? [] : null; // until it is whole
        private long _program; // the call that runs the host command, or 0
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
            NoteIfLost();
            int size = await NextSizeAsync(buffer.Length);
            int n = await inner.ReadAsync(buffer[..size], cancellationToken);
            FindProgram(buffer.Span[..n]);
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
                NoteIfLost();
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
            NoteIfLost(); // before anyone can notice
            await inner.DisposeAsync();
        }

        /// <summary>A connection lost right after a call's last frame only hits the next call that gets it.</summary>
        private void NoteIfLost()
        {
            if (Interlocked.Read(ref _untilLost) < 0)
                owner._hit[_program != 0 ? _program : owner._call.Value] = true;
        }

        private void FindProgram(ReadOnlySpan<byte> read)
        {
            if (_firstFrame is not { } first)
                return;
            first.AddRange(read);
            ReadOnlySpan<byte> bytes = CollectionsMarshal.AsSpan(first);
            if (bytes.Length < Frames.HeaderSize)
                return;
            int end = Frames.HeaderSize + (int)Frames.ReadHeader(bytes).Length - 1; // the length includes the type
            if (bytes.Length < end)
                return;
            HostCommandStart start = HostCommandStart.Decode(
                bytes[Frames.HeaderSize..end].ToArray()
            );
            _program = long.Parse(start.Arguments[^1], CultureInfo.InvariantCulture);
            _firstFrame = null;
            Interlocked.Exchange(ref _untilLost, untilLost);
        }
    }
}
