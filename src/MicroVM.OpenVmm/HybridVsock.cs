using System.Net.Sockets;
using System.Text;

namespace MicroVM.OpenVmm;

/// <summary>
/// Host side of OpenVMM's hybrid vsock: connect to the Unix socket, send "CONNECT &lt;port&gt;\n", read "OK &lt;n&gt;\n",
/// then the stream is raw. A host half-close reaches the guest as a full close, so callers must not half-close.
/// </summary>
internal static class HybridVsock
{
    public static async Task<NetworkStream> ConnectAsync(
        string socketPath,
        uint port,
        CancellationToken ct
    )
    {
        Socket s = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct)
                .ConfigureAwait(false);
            NetworkStream stream = new(s, ownsSocket: true);
            await stream
                .WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {port}\n"), ct)
                .ConfigureAwait(false);
            string reply = await ReadReplyAsync(stream, port, ct).ConfigureAwait(false);
            if (!reply.StartsWith("OK ", StringComparison.Ordinal))
                throw new IOException($"vsock CONNECT {port} failed: '{reply}'.");
            return stream;
        }
        // On Windows, a cancel that comes just as a read begins ends it with SocketError.OperationAborted.
        catch (Exception e)
            when (ct.IsCancellationRequested && (e is SocketException or IOException))
        {
            s.Dispose();
            throw new OperationCanceledException(null, e, ct);
        }
        catch (SocketException e)
        {
            // openvmm is gone. Callers handle IOException, as for every other broken connection.
            s.Dispose();
            throw new IOException($"Could not connect to the VM's vsock: {e.Message}", e);
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The first connection from the guest to the host's <paramref name="port"/>: OpenVMM passes it on to the Unix
    /// socket "&lt;socketPath&gt;_&lt;port&gt;", with no handshake. That socket is open when this returns.
    /// </summary>
    public static async Task<NetworkStream> AcceptAsync(
        string socketPath,
        uint port,
        CancellationToken ct
    )
    {
        try
        {
            using Socket listener = new(
                AddressFamily.Unix,
                SocketType.Stream,
                ProtocolType.Unspecified
            );
            listener.Bind(new UnixDomainSocketEndPoint($"{socketPath}_{port}"));
            listener.Listen(1);
            Socket connection = await listener.AcceptAsync(ct).ConfigureAwait(false);
            return new NetworkStream(connection, ownsSocket: true);
        }
        catch (SocketException e)
        {
            throw new IOException($"Could not listen on the VM's vsock: {e.Message}", e);
        }
    }

    /// <summary>The reply line without its newline.</summary>
    private static async Task<string> ReadReplyAsync(Stream stream, uint port, CancellationToken ct)
    {
        // One byte at a time, so no stream data after the reply is consumed.
        StringBuilder line = new();
        byte[] one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0)
                throw new IOException(
                    $"The VM closed the connection to vsock port {port}: nothing in the guest is listening, or too many connections are open."
                );
            if (one[0] == '\n')
                return line.ToString();
            if (line.Length >= 64)
                throw new IOException($"Bad vsock handshake reply: '{line}'.");
            line.Append((char)one[0]);
        }
    }
}
