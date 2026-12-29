using System.Net.Sockets;
using MicroVM.OpenVmm;

namespace MicroVM.UnitTests.OpenVmm;

/// <summary>The host's side of vsock connections, with a plain Unix socket standing in for OpenVMM.</summary>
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

    /// <summary>In a host command the guest speaks first, so its first frame can arrive with the reply.</summary>
    [Theory]
    [InlineData("OK 1\n")]
    [InlineData("OK 1073741824\n")]
    public async Task WhatFollowsTheReplyStaysInTheStream(string reply)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Socket openVmm = Listen();
        Task<NetworkStream> connect = HybridVsock.ConnectAsync(SocketPath, 1024, ct);
        using Socket connection = await AcceptRequestAsync(openVmm, ct);
        await connection.SendAsync(Encoding.ASCII.GetBytes(reply + "ping"), ct);

        await using NetworkStream host = await connect.WaitAsync(TimeSpan.FromSeconds(10), ct);
        byte[] received = new byte[4];
        await host.ReadExactlyAsync(received, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal("ping"u8.ToArray(), received);
    }

    [Fact]
    public async Task ARefusedConnectionIsAnIoErrorWithThePort()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using Socket openVmm = Listen();
        Task<NetworkStream> connect = HybridVsock.ConnectAsync(SocketPath, 1024, ct);
        (await AcceptRequestAsync(openVmm, ct)).Dispose();
        IOException e = await Assert.ThrowsAsync<IOException>(() =>
            connect.WaitAsync(TimeSpan.FromSeconds(10), ct)
        );
        Assert.Contains("vsock port 1024", e.Message, StringComparison.Ordinal);
    }

    private Socket Listen()
    {
        Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(1);
        return listener;
    }

    private static async Task<Socket> AcceptRequestAsync(Socket openVmm, CancellationToken ct)
    {
        Socket connection = await openVmm.AcceptAsync(ct);
        await using NetworkStream stream = new(connection, ownsSocket: false);
        byte[] request = new byte["CONNECT 1024\n".Length];
        await stream.ReadExactlyAsync(request, ct);
        Assert.Equal("CONNECT 1024\n", Encoding.ASCII.GetString(request));
        return connection;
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
