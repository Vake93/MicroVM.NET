using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

public class InputWindowTests
{
    [Fact]
    public async Task ChunksComeInOrderAndTheEndIsNull()
    {
        InputWindow window = new();
        window.Add([1]);
        window.Add([2]);
        window.AddEnd();
        window.Complete();
        List<byte[]?> chunks = [];
        await foreach (byte[]? chunk in window.ReadAllAsync())
            chunks.Add(chunk);
        Assert.Equal(
            [
                [1],
                [2],
                null,
            ],
            chunks
        );
    }

    [Fact]
    public void MoreThanTheWindowIsRejectedUntilTakenChunksAreReported()
    {
        const int half = AgentProtocol.StdinWindow / 2;
        InputWindow window = new();
        for (int i = 0; i < AgentProtocol.StdinWindow; i++)
            window.Add([0]);
        for (int i = 0; i < half - 1; i++)
            Assert.Equal(0u, window.Taken());
        Assert.Equal((uint)half, window.Taken());
        for (int i = 0; i < half; i++)
            window.Add([0]);
        Assert.Throws<InvalidDataException>(() => window.Add([0]));
    }
}
