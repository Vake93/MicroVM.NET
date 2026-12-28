using System.Net;
using System.Net.Sockets;

namespace MicroVM.VmTests;

/// <summary>A TCP server on the host's 127.0.0.1 that greets each connection.</summary>
internal sealed class LoopbackServer : IDisposable
{
    public const string Greeting = "hello-from-host-loopback";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public LoopbackServer(CancellationToken ct)
    {
        _listener.Start();
        _ = Task.Run(
            async () =>
            {
                try
                {
                    while (true)
                    {
                        TcpClient c = await _listener.AcceptTcpClientAsync(ct);
                        _ = GreetAsync(c, ct);
                    }
                }
                catch (Exception e) when (IsExpected(e)) { }
            },
            ct
        );
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Dispose() => _listener.Stop();

    /// <summary>
    /// Greets, then reads until the client closes. Closing with the client's bytes unread would make Windows send a
    /// reset, and a reset can overtake the greeting on its way to the guest.
    /// </summary>
    private static async Task GreetAsync(TcpClient c, CancellationToken ct)
    {
        using (c)
            try
            {
                NetworkStream stream = c.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(Greeting + "\n"), ct);
                c.Client.Shutdown(SocketShutdown.Send);
                byte[] sink = new byte[256];
                while (await stream.ReadAsync(sink, ct) > 0) { }
            }
            catch (Exception e) when (IsExpected(e)) { }
    }

    private static bool IsExpected(Exception e) =>
        e
            is SocketException
                or IOException
                or OperationCanceledException
                or ObjectDisposedException;
}
