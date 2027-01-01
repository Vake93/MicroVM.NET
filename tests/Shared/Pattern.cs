namespace MicroVM.Tests;

/// <summary>Bytes that say which call they belong to and where in it, so lost, doubled or mixed up ones are found.</summary>
internal static class Pattern
{
    public static byte[] Bytes(long id, int count)
    {
        byte[] bytes = new byte[count];
        for (int i = 0; i < count; i++)
            bytes[i] = At(id, i);
        return bytes;
    }

    /// <summary>Reads to the end, and returns how many bytes came. Fails at the first wrong one.</summary>
    public static async Task<int> ReadToEndAsync(Stream stream, long id, CancellationToken ct)
    {
        byte[] buffer = new byte[50_000];
        int total = 0;
        while (await stream.ReadAsync(buffer, ct) is > 0 and int n)
        {
            Check(id, total, buffer.AsSpan(0, n));
            total += n;
        }
        return total;
    }

    public static void Check(long id, int position, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
            if (bytes[i] != At(id, position + i))
                throw new ChaosException($"Call {id}: wrong data at byte {position + i}.");
    }

    private static byte At(long id, int position) =>
        (byte)(id * 31 + position * 7 + (position >> 8) * 13 + (position >> 16));
}
