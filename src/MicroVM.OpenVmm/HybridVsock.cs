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
        // Never more than what must still come, so no stream data after the reply is consumed: "OK ", a number, a newline.
        const int Shortest = 5;
        byte[] line = new byte[64];
        int length = 0;
        while (length < line.Length)
        {
            int missing = Math.Max(1, Shortest - length);
            int n = await stream
                .ReadAsync(line.AsMemory(length, missing), ct)
                .ConfigureAwait(false);
            if (n == 0)
                throw new IOException(
                    $"The VM closed the connection to vsock port {port}: nothing in the guest is listening, or too many connections are open."
                );
            length += n;
            if (line[length - 1] == '\n')
                return Encoding.ASCII.GetString(line, 0, length - 1);
        }
        throw new IOException(
            $"Bad vsock handshake reply: '{Encoding.ASCII.GetString(line, 0, length)}'."
        );
    }
}
