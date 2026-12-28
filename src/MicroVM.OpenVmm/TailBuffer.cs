using System.Text;

namespace MicroVM.OpenVmm;

/// <summary>Keeps the last N bytes written. Thread-safe.</summary>
internal sealed class TailBuffer(int capacity)
{
    private readonly byte[] _buf = new byte[capacity];
    private readonly Lock _lock = new();
    private long _written;

    public void Append(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (data.Length >= _buf.Length)
                data = data[^_buf.Length..];
            int pos = (int)(_written % _buf.Length);
            int first = Math.Min(data.Length, _buf.Length - pos);
            data[..first].CopyTo(_buf.AsSpan(pos));
            data[first..].CopyTo(_buf);
            _written += data.Length;
        }
    }

    public void AppendLine(string line) => Append(Encoding.UTF8.GetBytes(line + "\n"));

    public override string ToString()
    {
        lock (_lock)
        {
            if (_written <= _buf.Length)
                return Encoding.UTF8.GetString(_buf, 0, (int)_written);
            int pos = (int)(_written % _buf.Length);
            byte[] ordered = new byte[_buf.Length];
            _buf.AsSpan(pos).CopyTo(ordered);
            _buf.AsSpan(0, pos).CopyTo(ordered.AsSpan(_buf.Length - pos));
            return Encoding.UTF8.GetString(ordered);
        }
    }
}
