using System.IO.Pipelines;

namespace MicroVM.VmTests;

/// <summary>LinuxVm.ReadFileAsync and WriteFileAsync. Each test has a folder of its own in the shared VM.</summary>
[Trait("Category", "Vm")]
public class GuestFileTests(AlpineVmFixture fixture) : IClassFixture<AlpineVmFixture>
{
    private readonly string _folder = "/tmp/" + Guid.NewGuid().ToString("N");

    private LinuxVm Vm => fixture.Vm;

    private static CancellationToken Timeout(int seconds = 60) =>
        VmTest.Timeout(TimeSpan.FromSeconds(seconds));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64 * 1024)]
    [InlineData(20 * 1024 * 1024 + 3)]
    public async Task ContentRoundTrips(int size)
    {
        CancellationToken ct = Timeout();
        byte[] content = new byte[size];
        new Random(size).NextBytes(content);
        string path = _folder + "/new folder/ü.bin"; // which doesn't exist yet

        await Vm.WriteFileAsync(path, content, cancellationToken: ct);
        Assert.Equal(content, await Vm.ReadFileAsync(path, ct));

        using MemoryStream source = new(content);
        await Vm.WriteFileAsync(path, source, cancellationToken: ct);
        using MemoryStream copy = new();
        await Vm.ReadFileAsync(path, copy, ct);
        Assert.Equal(content, copy.ToArray());
    }

    [Fact]
    public async Task ANewFileIsRootsAndReadableUnlessTheOptionsSayOtherwise()
    {
        CancellationToken ct = Timeout();
        await Vm.WriteFileAsync(_folder + "/plain", "x"u8.ToArray(), cancellationToken: ct);
        await Vm.WriteFileAsync(
            _folder + "/set",
            "x"u8.ToArray(),
            new GuestFileOptions
            {
                Owner = "nobody:daemon",
                Mode = UnixFileMode.UserRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite,
            },
            ct
        );
        Assert.Equal("root:root 644", await StatAsync("plain", ct));
        Assert.Equal("nobody:daemon 422", await StatAsync("set", ct)); // not cut down by the umask
        Assert.Equal("root:root 755", await StatAsync("", ct));
    }

    /// <summary>So a secret is at no time readable to others, also in a file that everybody could read before.</summary>
    [Fact]
    public async Task TheOwnerAndTheModeAreSetBeforeTheContentArrives()
    {
        CancellationToken ct = Timeout();
        await ShAsync("echo old >secret; chmod 644 secret", ct);
        Pipe content = new();
        Task write = Vm.WriteFileAsync(
            _folder + "/secret",
            content.Reader.AsStream(),
            new GuestFileOptions
            {
                Owner = "nobody:daemon",
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            },
            ct
        );
        await Vm.WaitUntilAsync(
            $"[ \"$(stat -c '%U:%G %a' {_folder}/secret)\" = 'nobody:daemon 600' ]",
            ct
        );
        Assert.False(write.IsCompleted);

        await content.Writer.WriteAsync("new"u8.ToArray(), ct);
        await content.Writer.CompleteAsync();
        await write;
        Assert.Equal("new", await ShAsync("cat secret", ct));
    }

    [Fact]
    public async Task OverwritingKeepsTheOwnerTheModeAndTheFileItself()
    {
        CancellationToken ct = Timeout();
        await ShAsync("echo a longer text >old; chown nobody old; chmod 640 old; ln old other", ct);
        await Vm.WriteFileAsync(_folder + "/old", "new"u8.ToArray(), cancellationToken: ct);
        Assert.Equal("nobody:root 640", await StatAsync("old", ct));
        Assert.Equal("new", await ShAsync("cat other", ct));

        // One option alone leaves the other as it was.
        await Vm.WriteFileAsync(
            _folder + "/old",
            "new"u8.ToArray(),
            new GuestFileOptions { Mode = UnixFileMode.UserRead },
            ct
        );
        Assert.Equal("nobody:root 400", await StatAsync("old", ct));
    }

    [Fact]
    public async Task SymlinksResolveInsideTheImage()
    {
        CancellationToken ct = Timeout();
        await ShAsync($"ln -s {_folder}/target link; ln -s /etc/alpine-release release", ct);
        await Vm.WriteFileAsync(
            _folder + "/link",
            "through the link"u8.ToArray(),
            cancellationToken: ct
        );
        Assert.Equal("through the link", await ShAsync("cat target", ct));
        Assert.Equal(
            await ShAsync("cat /etc/alpine-release", ct),
            Encoding.UTF8.GetString(await Vm.ReadFileAsync(_folder + "/release", ct))
        );
    }

    /// <summary>Linux follows a link before it goes to the parent folder, and so does every program in the guest.</summary>
    [Fact]
    public async Task TheParentOfASymlinkIsThatOfItsTarget()
    {
        CancellationToken ct = Timeout();
        await ShAsync(
            "mkdir -p real/sub; ln -s real/sub link; echo outer >x; echo inner >real/x",
            ct
        );
        string path = _folder + "/link/../x";
        Assert.Equal("inner\n", Encoding.UTF8.GetString(await Vm.ReadFileAsync(path, ct)));

        await Vm.WriteFileAsync(path, "new"u8.ToArray(), cancellationToken: ct);
        await Vm.WriteFileAsync(
            _folder + "/link/../made/y",
            "y"u8.ToArray(),
            cancellationToken: ct
        );
        Assert.Equal(
            "new y outer\n",
            await ShAsync("echo $(cat real/x; echo; cat real/made/y; echo; cat x)", ct)
        );

        // Without links it is as it looks.
        Assert.Equal(
            "outer\n"u8.ToArray(),
            await Vm.ReadFileAsync(_folder + "/real/sub/../../x", ct)
        );
        Assert.Equal("outer\n"u8.ToArray(), await Vm.ReadFileAsync("/.." + _folder + "/x", ct));
        await Vm.WriteFileAsync(_folder + "/created/../z", "z"u8.ToArray(), cancellationToken: ct);
        Assert.Equal("z\n", await ShAsync("echo $(cat z)", ct));
        foreach (string missing in new[] { "/missing/../x", "/x/../x" })
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                Vm.ReadFileAsync(_folder + missing, ct)
            );
    }

    /// <summary>Their size shows as 0.</summary>
    [Fact]
    public async Task KernelFilesCanBeReadAndWritten()
    {
        CancellationToken ct = Timeout();
        string version = Encoding.UTF8.GetString(await Vm.ReadFileAsync("/proc/version", ct));
        Assert.StartsWith("Linux version ", version, StringComparison.Ordinal);

        const string Setting = "/proc/sys/vm/swappiness";
        await Vm.WriteFileAsync(Setting, "42\n"u8.ToArray(), cancellationToken: ct);
        Assert.Equal("42\n", Encoding.UTF8.GetString(await Vm.ReadFileAsync(Setting, ct)));
    }

    [Fact]
    public async Task AMissingFileGivesAFileNotFoundException()
    {
        CancellationToken ct = Timeout();
        foreach (string path in new[] { "/etc/nothing", "/nothing/at/all" })
        {
            FileNotFoundException e = await Assert.ThrowsAsync<FileNotFoundException>(() =>
                Vm.ReadFileAsync(path, ct)
            );
            Assert.Equal(path, e.FileName);
            Assert.Equal($"Could not read {path} in the guest: It doesn't exist.", e.Message);
        }
    }

    /// <summary>Not even root may write a read-only sysctl.</summary>
    [Fact]
    public async Task AFileThatMayNotBeWrittenGivesAnUnauthorizedAccessException()
    {
        const string Setting = "/proc/sys/kernel/ostype";
        UnauthorizedAccessException e = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            Vm.WriteFileAsync(Setting, "x"u8.ToArray(), cancellationToken: Timeout())
        );
        Assert.StartsWith($"Could not write {Setting} in the guest: ", e.Message);
    }

    [Fact]
    public async Task OtherFailuresSayWhy()
    {
        CancellationToken ct = Timeout();
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.ReadFileAsync("/etc", ct)
        );
        Assert.Equal("Could not read /etc in the guest: It is a directory.", e.Message);

        e = await FailToWriteAsync("/etc", null);
        Assert.Equal("Could not write /etc in the guest: It is a directory.", e.Message);

        e = await FailToWriteAsync("/etc/passwd/x", null);
        Assert.StartsWith("Could not write /etc/passwd/x in the guest: ", e.Message);

        e = await FailToWriteAsync(_folder + "/x", new GuestFileOptions { Owner = "who" });
        Assert.Contains("User 'who' is not in the image's /etc/passwd.", e.Message);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Vm.ReadFileAsync(_folder + "/x", ct));
        await FailToWriteAsync(_folder + "/new/../x", new GuestFileOptions { Owner = "who" });
        Assert.Equal("", await ShAsync("ls", ct)); // nor a folder

        Task<LinuxVmException> FailToWriteAsync(string path, GuestFileOptions? options) =>
            Assert.ThrowsAsync<LinuxVmException>(() =>
                Vm.WriteFileAsync(path, "x"u8.ToArray(), options, ct)
            );
    }

    /// <summary>/dev/shm holds half of the VM's memory. The stream has no end, so only the failure can stop it.</summary>
    [Fact]
    public async Task AFullDiskEndsTheWrite()
    {
        CancellationToken ct = Timeout();
        const string Big = "/dev/shm/big";
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.WriteFileAsync(Big, new EndlessStream(), cancellationToken: ct)
        );
        await Vm.ExecAsync(["rm", Big], ct);
        Assert.Contains("No space left on device", e.Message, StringComparison.Ordinal);
    }

    /// <summary>The guest decides how long a file is, and this one has no end.</summary>
    [Fact]
    public async Task AFileOverTheLimitEndsTheRead()
    {
        CancellationToken ct = Timeout();
        LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.ReadFileAsync("/dev/zero", ct)
        );
        Assert.StartsWith(
            "Could not read /dev/zero in the guest: it is larger than 67108864 bytes.",
            e.Message
        );

        await ShAsync("printf 12345 >five", ct);
        Assert.Equal("12345"u8.ToArray(), await Vm.ReadFileAsync(_folder + "/five", 5, ct));
        await Assert.ThrowsAsync<LinuxVmException>(() =>
            Vm.ReadFileAsync(_folder + "/five", 4, ct)
        );
        await WaitForHelpersAsync("", ct);
    }

    [Fact]
    public async Task CancellingEndsTheHelper()
    {
        CancellationToken ct = Timeout();
        await ShAsync("mkfifo pipe", ct); // opening it waits for the other side
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<byte[]> read = Vm.ReadFileAsync(_folder + "/pipe", cancel.Token);
        Pipe silent = new();
        Task write = Vm.WriteFileAsync(
            _folder + "/file",
            silent.Reader.AsStream(),
            cancellationToken: cancel.Token
        );
        await WaitForHelpersAsync("read-file write-file", ct);
        Assert.False(read.IsCompleted || write.IsCompleted);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await WaitForHelpersAsync("", ct);
    }

    /// <summary>Waits until these are the names of the helpers that copy a file.</summary>
    private Task WaitForHelpersAsync(string expected, CancellationToken ct) =>
        Vm.WaitUntilAsync(
            "[ \"$(ps -o comm | grep -x '.*-file' | sort | xargs)\" = \"$TEXT\" ]",
            ct,
            text: expected
        );

    /// <summary>A helper copies one file after another, so nothing of a call may be left for the next.</summary>
    [Fact]
    public async Task FailuresAndLargeFilesDoNotDisturbTheNextCall()
    {
        CancellationToken ct = Timeout();
        byte[] large = new byte[3_000_000];
        new Random(1).NextBytes(large);
        for (int i = 0; i < 10; i++)
        {
            await Vm.WriteFileAsync(_folder + "/large", large, cancellationToken: ct);
            await Assert.ThrowsAsync<FileNotFoundException>(() =>
                Vm.ReadFileAsync(_folder + "/none", ct)
            );
            await Assert.ThrowsAsync<LinuxVmException>(() => // most of it is never read
                Vm.WriteFileAsync(_folder, large, cancellationToken: ct)
            );
            byte[] small = [(byte)i];
            await Vm.WriteFileAsync(_folder + "/small", small, cancellationToken: ct);
            Assert.Equal(large, await Vm.ReadFileAsync(_folder + "/large", ct));
            Assert.Equal(small, await Vm.ReadFileAsync(_folder + "/small", ct));
        }
    }

    /// <summary>More than the agent has threads.</summary>
    [Fact]
    public async Task ManyAtOnceDontBlockTheAgent()
    {
        CancellationToken ct = Timeout();
        await ShAsync("mkfifo pipe", ct);
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] stuck =
        [
            .. Enumerable
                .Range(0, 16)
                .Select(_ => Vm.ReadFileAsync(_folder + "/pipe", cancel.Token)),
        ];
        await Task.WhenAll(
            Enumerable
                .Range(0, 32)
                .Select(async i =>
                {
                    byte[] content = [.. Enumerable.Repeat((byte)i, 100_000)];
                    await Vm.WriteFileAsync($"{_folder}/{i}", content, cancellationToken: ct);
                    Assert.Equal(content, await Vm.ReadFileAsync($"{_folder}/{i}", ct));
                })
        );
        Assert.All(stuck, t => Assert.False(t.IsCompleted));
        await cancel.CancelAsync();
        foreach (Task t in stuck)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t);
    }

    [Fact]
    public async Task WorksWithoutAShellAndInSharesAndEndsWithTheVm()
    {
        VmTest.RequireHypervisor();
        CancellationToken ct = Timeout(180);
        string folder = Directory.CreateTempSubdirectory("microvm-files-").FullName;
        try
        {
            await using LinuxVm vm = await LinuxVm.StartAsync(
                new LinuxVmOptions
                {
                    Image = "hello-world", // one static program, no shell
                    StartMainProcess = false,
                    Shares =
                    [
                        new Share(folder, "/rw"),
                        new Share(folder, "/ro") { ReadOnly = true },
                    ],
                },
                ct
            );
            // The image has no /etc/passwd or /etc/group either.
            foreach (string user in new[] { "", "65532:65532" })
            {
                ExecOptions options = new() { User = user };
                ExecResult hello = await vm.ExecAsync(["/hello"], options, ct);
                Assert.True(hello.ExitCode == 0, hello.ToString());
                Assert.Contains(
                    "Hello from Docker!",
                    hello.StandardOutput,
                    StringComparison.Ordinal
                );
            }

            await vm.WriteFileAsync("/etc/app/config", "a=1"u8.ToArray(), cancellationToken: ct);
            Assert.Equal("a=1"u8.ToArray(), await vm.ReadFileAsync("/etc/app/config", ct));

            await vm.WriteFileAsync(
                "/rw/sub/shared",
                "from the guest"u8.ToArray(),
                cancellationToken: ct
            );
            string onHost = Path.Combine(folder, "sub", "shared");
            Assert.Equal("from the guest", await File.ReadAllTextAsync(onHost, ct));
            Assert.Equal(
                "from the guest"u8.ToArray(),
                await vm.ReadFileAsync("/ro/sub/shared", ct)
            );
            LinuxVmException e = await Assert.ThrowsAsync<LinuxVmException>(() =>
                vm.WriteFileAsync("/ro/sub/shared", "x"u8.ToArray(), cancellationToken: ct)
            );
            Assert.Contains("Read-only file system", e.Message, StringComparison.Ordinal);

            Pipe endless = new(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
            Task write = vm.WriteFileAsync(
                "/file",
                endless.Reader.AsStream(),
                cancellationToken: ct
            );
            await endless.Writer.WriteAsync("x"u8.ToArray(), ct); // until the call has taken it
            Assert.False(write.IsCompleted);
            await vm.StopAsync(TimeSpan.Zero, ct);
            Exception? stopped = await Record.ExceptionAsync(() =>
                write.WaitAsync(TimeSpan.FromSeconds(10), ct)
            );
            Assert.True(
                stopped is InvalidOperationException or LinuxVmException,
                $"The write gave {stopped}"
            );
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task<string> ShAsync(string script, CancellationToken ct)
    {
        ExecResult r = await Vm.ExecAsync(
            ["sh", "-c", $"mkdir -p {_folder} && cd {_folder} && {{ {script}; }}"],
            ct
        );
        Assert.True(r.ExitCode == 0, r.StandardError);
        return r.StandardOutput;
    }

    /// <summary>"owner:group mode"</summary>
    private async Task<string> StatAsync(string name, CancellationToken ct) =>
        (await ShAsync($"stat -c '%U:%G %a' {_folder}/{name}", ct)).TrimEnd();

    /// <summary>Zeros without an end.</summary>
    private sealed class EndlessStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Clear();
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
