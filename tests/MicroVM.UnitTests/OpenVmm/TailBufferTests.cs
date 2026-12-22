using MicroVM.OpenVmm;

namespace MicroVM.UnitTests.OpenVmm;

/// <summary>The ring buffer behind every console tail and OpenVMM log in a VmFailedException.</summary>
public class TailBufferTests
{
    [Fact]
    public void ShorterThanTheCapacityKeepsEverything()
    {
        TailBuffer tail = new(16);
        tail.Append("abc"u8);
        tail.AppendLine("de");
        Assert.Equal("abcde\n", tail.ToString());
    }

    [Theory]
    [InlineData(new[] { 5, 7, 3, 11, 1, 9, 16, 2 })] // uneven chunks that wrap at different offsets
    [InlineData(new[] { 16 })] // exactly the capacity
    [InlineData(new[] { 3, 40, 5 })] // one chunk larger than the buffer
    [InlineData(new[] { 15, 1, 15, 1 })] // ends exactly on the boundary
    public void KeepsTheLastCapacityBytes(int[] chunks)
    {
        const int Capacity = 16;
        TailBuffer tail = new(Capacity);
        StringBuilder all = new();
        int next = 0;
        foreach (int length in chunks)
        {
            StringBuilder chunk = new();
            for (int i = 0; i < length; i++)
                chunk.Append((char)('a' + (next++ % 26)));
            all.Append(chunk);
            tail.Append(Encoding.ASCII.GetBytes(chunk.ToString()));
        }
        string expected = all.ToString();
        if (expected.Length > Capacity)
            expected = expected[^Capacity..];
        Assert.Equal(expected, tail.ToString());
    }
}
