using System.Security.Cryptography;

namespace MicroVM.Images;

/// <summary>A content digest, "sha256:" followed by 64 lowercase hex digits. Only sha256 is supported.</summary>
internal readonly record struct Digest
{
    public string Hex { get; }

    Digest(string hex) => Hex = hex;

    public override string ToString() => "sha256:" + Hex;

    public static Digest Parse(string value)
    {
        if (!TryParse(value, out var d))
            throw new ImagePipelineException(
                $"Invalid or unsupported digest '{Truncate(value)}'. Only sha256 digests are supported."
            );
        return d;
    }

    public static bool TryParse(string? value, out Digest digest)
    {
        digest = default;
        if (
            value is null
            || !value.StartsWith("sha256:", StringComparison.Ordinal)
            || value.Length != 7 + 64
        )
            return false;
        foreach (var c in value.AsSpan(7))
            if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c))
                return false;
        digest = new Digest(value[7..]);
        return true;
    }

    public static Digest FromHash(ReadOnlySpan<byte> sha256) =>
        new(Convert.ToHexStringLower(sha256));

    public static Digest Of(ReadOnlySpan<byte> data) => FromHash(SHA256.HashData(data));

    static string Truncate(string s) => s.Length > 80 ? s[..80] + "..." : s;
}
