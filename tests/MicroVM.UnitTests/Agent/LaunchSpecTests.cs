using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

public class LaunchSpecTests
{
    [Fact]
    public void RoundTrips()
    {
        LaunchSpec spec = new(
            "alice:devs",
            "/work",
            "/rootfs/dev/pts/0",
            ["A=1", "EMPTY=", "SPACES=a b"],
            ["sh", "-c", "echo \"$A\"", ""]
        );
        LaunchSpec back = LaunchSpec.Parse(spec.Serialize());
        Assert.Equal(spec.User, back.User);
        Assert.Equal(spec.Cwd, back.Cwd);
        Assert.Equal(spec.Env, back.Env);
        Assert.Equal(spec.Argv, back.Argv);
        Assert.Equal(spec.Terminal, back.Terminal);
    }

    [Fact]
    public void RejectsMalformedFiles()
    {
        Assert.Throws<ArgumentException>(() => Parse("", "/", "", "1")); // truncated
        Assert.Throws<ArgumentException>(() => Parse("", "/", "", "0", "0")); // no command
        Assert.Throws<ArgumentException>(() => Parse("", "/", "", "0", "1", "ls", "x")); // extra
        Assert.Throws<FormatException>(() => Parse("", "/", "", "x", "1", "ls"));
        Assert.Throws<ArgumentException>(() => LaunchSpec.Parse(""));

        static LaunchSpec Parse(params string[] fields) =>
            LaunchSpec.Parse(string.Join('\0', fields));
    }
}
