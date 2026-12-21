using System.Net.Sockets;
using System.Text;

namespace M0.Spike;

/// <summary>Host side of OpenVMM's hybrid vsock: Unix socket, then "CONNECT port\n" / "OK ...\n".</summary>
static class VsockClient
{
    public static async Task<NetworkStream> ConnectAsync(
        string socketPath,
        uint port,
        CancellationToken ct
    )
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
            var stream = new NetworkStream(s, ownsSocket: true);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {port}\n"), ct);

            // Read the reply one byte at a time so no stream data is consumed.
            var line = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(one, ct) == 0)
                    throw new IOException(
                        $"vsock closed during handshake for port {port} after '{line}'"
                    );
                if (one[0] == '\n')
                    break;
                line.Append((char)one[0]);
                if (line.Length > 64)
                    throw new IOException($"bad vsock handshake reply '{line}'");
            }
            if (!line.ToString().StartsWith("OK ", StringComparison.Ordinal))
                throw new IOException($"vsock CONNECT {port} failed: '{line}'");
            return stream;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }
}
