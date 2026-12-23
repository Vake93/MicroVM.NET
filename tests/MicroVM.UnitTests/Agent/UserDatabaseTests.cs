using MicroVM.Agent;

namespace MicroVM.UnitTests.Agent;

public class UserDatabaseTests
{
    const string Passwd = """
        root:x:0:0:root:/root:/bin/sh
        daemon:x:1:1:daemon:/usr/sbin:/sbin/nologin
        # a comment
        alice:x:1234:1234:Alice:/home/alice:/bin/sh
        nohome:x:1500:1500::::
        broken:x:notanumber:1
        """;

    const string Group = """
        root:x:0:root
        wheel:x:10:root,alice
        alice:x:1234:
        devs:x:2000:bob, alice
        staff:x:50:
        """;

    [Fact]
    public void EmptyIsRoot()
    {
        ResolvedUser u = UserDatabase.Resolve("", Passwd, Group);
        Assert.Equal((0u, 0u, "/root"), (u.Uid, u.Gid, u.Home));
        Assert.Equal([0u, 10u], u.Groups);
    }

    [Fact]
    public void NameGetsPrimaryAndSupplementaryGroups()
    {
        ResolvedUser u = UserDatabase.Resolve("alice", Passwd, Group);
        Assert.Equal((1234u, 1234u, "/home/alice"), (u.Uid, u.Gid, u.Home));
        Assert.Equal([1234u, 10u, 2000u], u.Groups);
    }

    [Fact]
    public void NumericUidUsesPasswdWhenPresent()
    {
        ResolvedUser u = UserDatabase.Resolve("1234", Passwd, Group);
        Assert.Equal((1234u, 1234u), (u.Uid, u.Gid));
        Assert.Contains(2000u, u.Groups);
    }

    [Fact]
    public void NumericUidNotInPasswdGetsGroupZeroAndRootHome()
    {
        ResolvedUser u = UserDatabase.Resolve("4242", Passwd, Group);
        Assert.Equal((4242u, 0u, "/"), (u.Uid, u.Gid, u.Home));
        Assert.Equal([0u], u.Groups);
    }

    [Fact]
    public void ExplicitGroupReplacesSupplementaryGroups()
    {
        Assert.Equal([50u], UserDatabase.Resolve("alice:staff", Passwd, Group).Groups);
        ResolvedUser u = UserDatabase.Resolve("1234:77", Passwd, Group);
        Assert.Equal((1234u, 77u), (u.Uid, u.Gid));
        Assert.Equal([77u], u.Groups);
    }

    [Fact]
    public void UnknownNamesFailClearly()
    {
        Assert.Contains(
            "'bob' is not in the image's /etc/passwd",
            Assert
                .Throws<ArgumentException>(() => UserDatabase.Resolve("bob", Passwd, Group))
                .Message,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "'nogroup' is not in the image's /etc/group",
            Assert
                .Throws<ArgumentException>(() =>
                    UserDatabase.Resolve("alice:nogroup", Passwd, Group)
                )
                .Message,
            StringComparison.Ordinal
        );
        Assert.Throws<ArgumentException>(() => UserDatabase.Resolve(":10", Passwd, Group));
    }

    [Fact]
    public void MissingFilesStillAllowNumericUsers()
    {
        ResolvedUser u = UserDatabase.Resolve("1000:1000", null, null);
        Assert.Equal((1000u, 1000u, "/"), (u.Uid, u.Gid, u.Home));
        Assert.Throws<ArgumentException>(() => UserDatabase.Resolve("alice", null, null));
    }

    [Fact]
    public void EmptyHomeFallsBack()
    {
        Assert.Equal("/", UserDatabase.Resolve("nohome", Passwd, Group).Home);
    }
}

public class LaunchSpecTests
{
    [Fact]
    public void RoundTripsThroughArguments()
    {
        LaunchSpec spec = new(
            "alice:devs",
            "/work",
            "/rootfs/dev/pts/0",
            ["A=1", "EMPTY=", "SPACES=a b"],
            ["sh", "-c", "echo \"$A\"", ""]
        );
        LaunchSpec back = LaunchSpec.Parse([.. spec.ToArguments()]);
        Assert.Equal(spec.User, back.User);
        Assert.Equal(spec.Cwd, back.Cwd);
        Assert.Equal(spec.Env, back.Env);
        Assert.Equal(spec.Argv, back.Argv);
        Assert.Equal(spec.Terminal, back.Terminal);
    }

    [Fact]
    public void RejectsMalformedArguments()
    {
        Assert.Throws<ArgumentException>(() => LaunchSpec.Parse(["--exec", "", "/", "", "1"])); // truncated
        Assert.Throws<ArgumentException>(() => LaunchSpec.Parse(["--exec", "", "/", "", "0", "0"])); // no command
        Assert.Throws<ArgumentException>(() =>
            LaunchSpec.Parse(["--exec", "", "/", "", "0", "1", "ls", "x"])
        ); // extra
        Assert.Throws<FormatException>(() =>
            LaunchSpec.Parse(["--exec", "", "/", "", "x", "1", "ls"])
        );
        Assert.Throws<ArgumentException>(() => LaunchSpec.Parse(["--other"]));
    }
}
