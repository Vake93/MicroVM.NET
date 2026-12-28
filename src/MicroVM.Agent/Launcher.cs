namespace MicroVM.Agent;

/// <summary>
/// Launcher mode (SPEC section 8): a child of the agent that becomes the target command, never returning on success.
/// A failure goes to the agent through the <see cref="StartPipe"/>, with the exit code a shell would give: 127 not
/// found, 126 not executable, 125 setup failed.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class Launcher
{
    public const string Root = "/rootfs";

    /// <summary>
    /// How many open files a command may ask for, and how many it gets unasked: the usual Linux values. More than 1024
    /// unasked breaks programs that use select().
    /// </summary>
    public const ulong MaxOpenFiles = 512 * 1024;
    private const ulong DefaultOpenFiles = 1024;

    public const string DefaultPath =
        "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    /// <summary>/init --exec &lt;file&gt; &lt;start pipe&gt;</summary>
    public static int Run(string[] args)
    {
        // First, and before chroot: the path is the agent's.
        int pipe = StartPipe.Open(args[2]);
        if (pipe < 0)
        {
            Console.Error.Write(LastError($"open {args[2]}")); // which the agent reports
            return 125;
        }
        StartFailure failure;
        try
        {
            failure = Launch(LaunchSpec.Load(args[1]), pipe);
        }
        catch (Exception e) // the agent would take an end without a report for a start
        {
            failure = new StartFailure(125, InSentence(e.Message));
        }
        StartPipe.Report(pipe, failure);
        return failure.ExitCode;
    }

    /// <summary>Only returns on failure.</summary>
    private static StartFailure Launch(LaunchSpec spec, int pipe)
    {
        // Its own session and process group, so the agent can signal everything it starts with kill(-pid).
        Native.setsid();
        // Before chroot: the path is the agent's view of the image's devpts.
        if (spec.Terminal.Length > 0 && UseTerminal(spec.Terminal) is { } terminalFailure)
            return new StartFailure(125, terminalFailure);
        if (EnterRoot() is { } rootFailure)
            return new StartFailure(125, rootFailure);
        if (Native.SetOpenFileLimit(DefaultOpenFiles, MaxOpenFiles) != 0)
            return new StartFailure(125, LastError("open file limit"));

        ResolvedUser user = ResolveUser(spec.User);
        // Each step returns why it failed, and the first failure skips the rest.
        string cwd = spec.Cwd.Length == 0 ? "/" : spec.Cwd;
        if ((OwnStandardStreams(user.Uid) ?? SwitchTo(user) ?? ChangeDirectory(cwd)) is { } failure)
            return new StartFailure(125, failure);

        List<string> env = TargetEnvironment(spec.Env, user.Home);
        Native.ResetSignalsForExec();
        StartPipe.ReportReady(pipe);
        return Exec(spec.Argv, env);
    }

    /// <summary>From the image's own users: call it after <see cref="EnterRoot"/>.</summary>
    public static ResolvedUser ResolveUser(string spec) =>
        UserDatabase.Resolve(spec, ReadOrNull("/etc/passwd"), ReadOrNull("/etc/group"));

    /// <summary>null on success.</summary>
    public static string? EnterRoot()
    {
        if (Native.chroot(Root) != 0)
            return LastError($"chroot {Root}");
        if (Native.chdir("/") != 0)
            return LastError("chdir /");
        return null;
    }

    /// <summary>
    /// The pipes, or the terminal, are root's: without this, another user can't open /dev/stdout. null on success.
    /// </summary>
    private static string? OwnStandardStreams(uint uid)
    {
        for (int fd = 0; fd <= 2; fd++)
            if (Native.fchown(fd, uid, uint.MaxValue) != 0) // the group stays as it is
                return LastError($"fchown {fd}");
        return null;
    }

    /// <summary>The groups first and the user last, while still allowed to. null on success.</summary>
    private static string? SwitchTo(ResolvedUser user)
    {
        if (Native.SetThreadGroups(user.Groups) != 0)
            return LastError("setgroups");
        if (Native.SetThreadGid(user.Gid) != 0)
            return LastError($"setgid {user.Gid}");
        if (Native.SetThreadUid(user.Uid) != 0)
            return LastError($"setuid {user.Uid}");
        return null;
    }

    /// <summary>After the switch of user, so the user's own permissions apply. null on success.</summary>
    private static string? ChangeDirectory(string cwd) =>
        Native.chdir(cwd) != 0 ? LastError($"working directory {cwd}") : null;

    /// <summary>The spec's environment, with PATH and HOME added if missing.</summary>
    private static List<string> TargetEnvironment(IReadOnlyList<string> specified, string home)
    {
        List<string> env = [.. specified];
        if (!env.Any(e => e.StartsWith("PATH=", StringComparison.Ordinal)))
            env.Add("PATH=" + DefaultPath);
        if (!env.Any(e => e.StartsWith("HOME=", StringComparison.Ordinal)))
            env.Add("HOME=" + home);
        return env;
    }

    /// <summary>execvp's search, but with the PATH from the target's environment. Only returns on failure.</summary>
    private static StartFailure Exec(IReadOnlyList<string> argv, List<string> env)
    {
        string name = argv[0];
        if (name.Contains('/', StringComparison.Ordinal))
            return Failure(name, "it", Native.Exec(name, argv, env));

        string path = env.LastOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))?[5..]
            ?? DefaultPath;
        StartFailure? found = null; // the first file of that name, if none of them can run
        foreach (string dir in path.Split(':'))
        {
            string candidate = (dir.Length == 0 ? "." : dir).TrimEnd('/') + "/" + name;
            int errno = Native.Exec(candidate, argv, env);
            if (errno is not (Native.ENOENT or Native.ENOTDIR or Native.EACCES))
                return Failure(candidate, candidate, errno);
            if (errno == Native.EACCES || File.Exists(candidate))
                found ??= Failure(candidate, candidate, errno);
        }
        return found ?? new StartFailure(127, "command not found");
    }

    /// <summary>Why execve failed. <paramref name="subject"/> is what the message calls the file.</summary>
    private static StartFailure Failure(string file, string subject, int errno) =>
        errno switch
        {
            Native.ENOENT or Native.ENOTDIR => new(
                127,
                WhyNot(file, errno) is { } reason
                    ? $"{subject} {reason}"
                    : "no such file or directory"
            ),
            Native.EACCES => new(126, "permission denied"),
            Native.ENOEXEC => new(126, $"{subject} {WhyNot(file, errno) ?? NotAProgram}"),
            _ => new(126, InSentence(Native.ErrnoText(errno))),
        };

    private const string NotAProgram =
        "is neither a program for this CPU nor a script with a #! line";

    /// <summary>
    /// For a file that exists: what is wrong with it, or with an interpreter it needs, as execve's error can be about
    /// either. null if that can't be told.
    /// </summary>
    private static string? WhyNot(string file, int errno, int depth = 0)
    {
        const int MaxDepth = 5; // the kernel follows about as many interpreters
        if (depth > MaxDepth || ReadHead(file) is not { } head)
            return null;
        if (errno == Native.ENOEXEC && !head.AsSpan().StartsWith("#!"u8))
            return NotAProgram;
        return ProgramFile.FindInterpreter(head) switch
        {
            null => null,
            ['/', .., '\r'] =>
                "has Windows line endings (CR LF); a script's #! line must end with LF",
            string interpreter when !File.Exists(interpreter) =>
                $"needs {interpreter}, which isn't in the image",
            string interpreter => WhyNot(interpreter, errno, depth + 1) is { } reason
                ? $"needs {interpreter}, which {reason}"
                : null,
        };
    }

    /// <summary>null if the file doesn't exist or can't be read.</summary>
    private static byte[]? ReadHead(string file)
    {
        try
        {
            using FileStream program = File.OpenRead(file);
            byte[] head = new byte[ProgramFile.HeadSize];
            return head[..program.ReadAtLeast(head, head.Length, throwOnEndOfStream: false)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Makes the terminal this session's controlling terminal and fds 0, 1 and 2. null on success.</summary>
    private static string? UseTerminal(string path)
    {
        int fd = Native.open(path, Native.O_RDWR);
        if (fd < 0)
            return LastError($"open {path}");
        if (Native.ioctl(fd, Native.TIOCSCTTY, 0) != 0)
            return LastError($"controlling terminal {path}");
        for (int target = 0; target <= 2; target++)
            if (Native.dup2(fd, target) < 0)
                return LastError($"dup2 {path}");
        if (fd > 2)
            Native.close(fd);
        return null;
    }

    /// <summary>"what: why", for the libc call that just failed.</summary>
    private static string LastError(string what) =>
        $"{what}: {InSentence(Native.ErrnoText(Native.Errno))}";

    /// <summary>Without the capital: a reason follows "Could not start x: ". Leaves "I/O error" alone.</summary>
    private static string InSentence(string text) =>
        text.Length > 1 && char.IsLower(text[1])
            ? char.ToLowerInvariant(text[0]) + text[1..]
            : text;

    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
