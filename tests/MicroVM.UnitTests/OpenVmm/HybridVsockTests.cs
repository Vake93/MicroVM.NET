using System.Net.Sockets;
using MicroVM.OpenVmm;

namespace MicroVM.UnitTests.OpenVmm;

/// <summary>The host's side of a connection the guest makes, with a plain Unix socket standing in for OpenVMM.</summary>
public sealed class HybridVsockTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mvm-").FullName;

    private string SocketPath => Path.Combine(_dir, "v.sock");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task AcceptIsOpenOnceItReturnsAndGivesTheRawStream()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Task<NetworkStream> accept = HybridVsock.AcceptAsync(SocketPath, 1025, ct);

        using Socket guest = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        guest.Connect(new UnixDomainSocketEndPoint(SocketPath + "_1025"));
        await guest.SendAsync("ping"u8.ToArray(), ct);

        await using NetworkStream host = await accept.WaitAsync(TimeSpan.FromSeconds(10), ct);
        byte[] received = new byte[4];
        await host.ReadExactlyAsync(received, ct);
        Assert.Equal("ping"u8.ToArray(), received);
        await host.WriteAsync("pong"u8.ToArray(), ct);
        Assert.Equal(4, await guest.ReceiveAsync(received, ct));
        Assert.Equal("pong"u8.ToArray(), received);
    }

    [Fact]
    public async Task CancellingEndsTheWaitAndClosesTheSocket()
    {
        using CancellationTokenSource gone = new();
        Task<NetworkStream> accept = HybridVsock.AcceptAsync(SocketPath, 1025, gone.Token);
        Assert.False(accept.IsCompleted);

        await gone.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accept);
        using Socket guest = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Assert.ThrowsAny<SocketException>(() =>
            guest.Connect(new UnixDomainSocketEndPoint(SocketPath + "_1025"))
        );
    }

    [Fact]
    public async Task APortThatCantBeOpenedIsAnIoError()
    {
        string missing = Path.Combine(_dir, "missing", "v.sock");
        await Assert.ThrowsAsync<IOException>(() =>
            HybridVsock.AcceptAsync(missing, 1025, TestContext.Current.CancellationToken)
        );
    }
}
