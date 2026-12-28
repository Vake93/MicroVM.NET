using MicroVM.Agent;

namespace MicroVM.UnitTests;

public class ExecRequestsTests
{
    private static readonly ImageRuntimeConfig Image = new()
    {
        Env = ["PATH=/usr/bin:/bin", "LANG=C", "BROKEN", "=nokey", "EQ=a=b"],
        Entrypoint = ["/docker-entrypoint.sh"],
        Cmd = ["nginx", "-g", "daemon off;"],
        WorkingDir = "/srv",
        User = "www",
    };

    private static LinuxVmOptions Options() => new() { Image = "x" };

    [Fact]
    public void MainUsesEntrypointPlusCmd()
    {
        ExecStart start = Require.NotNull(ExecRequests.ForMain(Image, Options()));
        Assert.Equal(["/docker-entrypoint.sh", "nginx", "-g", "daemon off;"], start.Argv);
        Assert.Equal("/srv", start.Cwd);
        Assert.Equal("www", start.User);
        Assert.Equal("/usr/bin:/bin", start.Env["PATH"]);
        Assert.Equal("a=b", start.Env["EQ"]);
        Assert.False(start.Env.ContainsKey("BROKEN"));
        Assert.False(start.Env.ContainsKey(""));
    }

    /// <summary>What `ENTRYPOINT [""]` in a Dockerfile leaves in the image.</summary>
    [Fact]
    public void AnEntrypointOfOneEmptyStringIsNone()
    {
        ImageRuntimeConfig image = new() { Entrypoint = [""], Cmd = ["nginx", "-t"] };
        ExecStart start = Require.NotNull(ExecRequests.ForMain(image, Options()));
        Assert.Equal(["nginx", "-t"], start.Argv);

        image.Cmd = null;
        LinuxVmException e = Assert.Throws<LinuxVmException>(() =>
            ExecRequests.ForMain(image, Options())
        );
        Assert.Contains("no main process", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImageCommandWithoutANameIsRejected()
    {
        ImageRuntimeConfig[] images =
        [
            new() { Cmd = ["", "x"] },
            new() { Entrypoint = ["", "x"], Cmd = ["y"] },
        ];
        foreach (ImageRuntimeConfig image in images)
        {
            LinuxVmException e = Assert.Throws<LinuxVmException>(() =>
                ExecRequests.ForMain(image, Options())
            );
            Assert.Contains("empty string", e.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Docker's rules for the image above. "-" stands for an option that isn't set, "" for an empty list.
    /// </summary>
    [Theory]
    [InlineData("-", "-", "/docker-entrypoint.sh nginx -g daemon_off;")]
    [InlineData("-", "nginx -t", "/docker-entrypoint.sh nginx -t")]
    [InlineData("-", "", "/docker-entrypoint.sh")]
    [InlineData("sh", "-", "sh")]
    [InlineData("sh -c", "ls", "sh -c ls")]
    [InlineData("", "sleep 1", "sleep 1")]
    public void EntrypointAndCommandWorkAsInDocker(
        string entrypoint,
        string command,
        string expected
    )
    {
        LinuxVmOptions options = new()
        {
            Image = "x",
            Entrypoint = List(entrypoint),
            Command = List(command),
        };
        options.Validate();
        ImageRuntimeConfig image = new()
        {
            Entrypoint = ["/docker-entrypoint.sh"],
            Cmd = ["nginx", "-g", "daemon_off;"],
        };
        ExecStart start = Require.NotNull(ExecRequests.ForMain(image, options));
        Assert.Equal(expected.Split(' '), start.Argv);

        static string[]? List(string text) =>
            text == "-" ? null : text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    [Fact]
    public void ThereNeedNotBeAMainProcess()
    {
        LinuxVmOptions options = new() { Image = "x", StartMainProcess = false };
        Assert.Null(ExecRequests.ForMain(Image, options));
        Assert.Null(ExecRequests.ForMain(null, options));
    }

    [Fact]
    public void ImageWithoutCommandNeedsOne()
    {
        LinuxVmException e = Assert.Throws<LinuxVmException>(() =>
            ExecRequests.ForMain(new ImageRuntimeConfig(), Options())
        );
        Assert.Contains("no main process", e.Message, StringComparison.Ordinal);
        Assert.Throws<LinuxVmException>(() => ExecRequests.ForMain(null, Options()));
        // An empty name counts only where it comes first.
        LinuxVmOptions unnamed = Options() with { Command = ["", "x"] };
        Assert.Throws<LinuxVmException>(() => ExecRequests.ForMain(null, unnamed));
        ExecStart start = Require.NotNull(ExecRequests.ForMain(Image, unnamed));
        Assert.Equal(["/docker-entrypoint.sh", "", "x"], start.Argv);
    }

    [Fact]
    public void EnvironmentLayersImageThenVmThenExec()
    {
        LinuxVmOptions vm = new()
        {
            Image = "x",
            Environment = { ["LANG"] = "en_US.UTF-8", ["VM"] = "1" },
            User = "root",
            WorkingDirectory = "/vm",
        };
        ExecStart start = ExecRequests.ForExec(
            Image,
            vm,
            new ExecOptions { Command = ["env"], Environment = { ["VM"] = "2", ["EXEC"] = "3" } }
        );
        Assert.Equal("en_US.UTF-8", start.Env["LANG"]);
        Assert.Equal("2", start.Env["VM"]);
        Assert.Equal("3", start.Env["EXEC"]);
        Assert.Equal("/usr/bin:/bin", start.Env["PATH"]);
        Assert.Equal(("root", "/vm"), (start.User, start.Cwd));

        ExecStart overridden = ExecRequests.ForExec(
            Image,
            vm,
            new ExecOptions
            {
                Command = ["id"],
                User = "1000:1000",
                WorkingDirectory = "/tmp",
            }
        );
        Assert.Equal(("1000:1000", "/tmp"), (overridden.User, overridden.Cwd));
    }

    [Fact]
    public void NoImageConfigMeansRootInSlash()
    {
        ExecStart start = ExecRequests.ForExec(
            null,
            Options(),
            new ExecOptions { Command = ["ls"] }
        );
        Assert.Equal(("", ""), (start.User, start.Cwd));
        Assert.Empty(start.Env);
    }

    [Fact]
    public void InvalidInputIsRejected()
    {
        LinuxVmOptions vm = Options();
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(null, vm, new ExecOptions { Command = [] })
        );
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(null, vm, new ExecOptions { Command = [""] })
        );
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(
                null,
                vm,
                new ExecOptions { Command = ["ls"], Environment = { ["A=B"] = "x" } }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(
                null,
                vm,
                new ExecOptions { Command = ["ls"], Environment = { ["A"] = "x\0y" } }
            )
        );
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(
                null,
                vm,
                new ExecOptions { Command = ["ls"], WorkingDirectory = "relative" }
            )
        );
    }

    /// <summary>execve would silently cut these off at the NUL.</summary>
    [Fact]
    public void NulCharactersAreRejected()
    {
        ExecOptions[] bad =
        [
            new() { Command = ["echo", "a\0b"] },
            new() { Command = ["echo"], WorkingDirectory = "/a\0b" },
            new() { Command = ["echo"], User = "root\0" },
        ];
        foreach (ExecOptions exec in bad)
            Assert.Throws<ArgumentException>(() => ExecRequests.ForExec(null, Options(), exec));
    }

    /// <summary>JSON allows it, though no image builder writes one.</summary>
    [Fact]
    public void ANullInTheImagesEnvironmentIsIgnored()
    {
        ImageRuntimeConfig image = Require.NotNull(
            System.Text.Json.JsonSerializer.Deserialize<ImageRuntimeConfig>(
                """{ "Env": [null, "LANG=C"], "Cmd": ["env"] }"""
            )
        );
        ExecStart start = Require.NotNull(ExecRequests.ForMain(image, Options()));
        Assert.Equal([new("LANG", "C")], start.Env);
    }

    [Fact]
    public void ACommandTooLargeToSendIsRejected()
    {
        ExecOptions Echo(int length) =>
            new()
            {
                Command = ["echo", new string('x', length)],
                Environment = { ["TERM"] = "é" }, // two bytes, so 14 with its name and both lengths
                Terminal = new TerminalSize(80, 24),
            };
        const int Largest = AgentProtocol.MaxPayload - ExecStart.MaxFixedSize - 8 - 14 - 8 - 4;

        ExecStart fits = ExecRequests.ForExec(null, Options(), Echo(Largest));
        Assert.Equal(Frames.HeaderSize + AgentProtocol.MaxPayload, fits.Encode().Length);
        Assert.Throws<ArgumentException>(() =>
            ExecRequests.ForExec(null, Options(), Echo(Largest + 1))
        );
        LinuxVmOptions main = new()
        {
            Image = "x",
            Command = ["echo", new string('x', AgentProtocol.MaxPayload)],
        };
        Assert.Throws<ArgumentException>(() => ExecRequests.ForMain(null, main));
    }

    [Fact]
    public void ATerminalSetsItsSizeAndADefaultTerm()
    {
        ExecStart start = ExecRequests.ForExec(
            null,
            Options(),
            new ExecOptions { Command = ["sh"], Terminal = new TerminalSize(120, 40) }
        );
        Assert.Equal(new MicroVM.Agent.TerminalSize(120, 40), start.Terminal);
        Assert.Equal("xterm-256color", start.Env["TERM"]);

        ExecStart own = ExecRequests.ForExec(
            null,
            Options(),
            new ExecOptions
            {
                Command = ["sh"],
                Terminal = new TerminalSize(80, 24),
                Environment = { ["TERM"] = "vt100" },
            }
        );
        Assert.Equal("vt100", own.Env["TERM"]);

        ExecStart none = ExecRequests.ForExec(
            null,
            Options(),
            new ExecOptions { Command = ["sh"] }
        );
        Assert.Null(none.Terminal);
        Assert.False(none.Env.ContainsKey("TERM"));
    }

    [Theory]
    [InlineData(0, 24)]
    [InlineData(80, 0)]
    [InlineData(65536, 24)]
    [InlineData(-1, 24)]
    public void TerminalSizesOutOfRangeAreRejected(int columns, int rows) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExecRequests.ForExec(
                null,
                Options(),
                new ExecOptions { Command = ["sh"], Terminal = new TerminalSize(columns, rows) }
            )
        );
}
