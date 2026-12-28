namespace MicroVM.Agent;

/// <summary>
/// Launcher mode (SPEC section 8): a child of the agent that becomes the target command, never returning on success.
/// Exit 127 not found, 126 not executable, 125 setup failed.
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
    const ulong DefaultOpenFiles = 1024;

    public const string DefaultPath =
        "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    public static int Run(string[] args)
    {
        LaunchSpec spec;
        try
        {
            spec = LaunchSpec.Load(args[1]);
        }
        catch (Exception e)
            when (e
                    is ArgumentException
                        or FormatException
                        or IOException
                        or UnauthorizedAccessException
                        or IndexOutOfRangeException
            )
        {
            return Fail(125, e.Message);
        }

        // Its own session and process group, so the agent can signal everything it starts with kill(-pid).
        Native.setsid();
        // Before chroot: the path is the agent's view of the image's devpts.
        if (spec.Terminal.Length > 0 && UseTerminal(spec.Terminal) is { } terminalFailure)
            return Fail(125, terminalFailure);
        if (EnterRoot() is { } rootFailure)
            return Fail(125, rootFailure);
        if (Native.SetOpenFileLimit(DefaultOpenFiles, MaxOpenFiles) != 0)
            return Fail(125, LastError("open file limit"));

        ResolvedUser user;
        try
        {
            user = ResolveUser(spec.User);
        }
        catch (ArgumentException e)
        {
            return Fail(125, e.Message);
        }

        // Each step returns why it failed, and the first failure skips the rest.
        string cwd = spec.Cwd.Length == 0 ? "/" : spec.Cwd;
        if ((OwnStandardStreams(user.Uid) ?? SwitchTo(user) ?? ChangeDirectory(cwd)) is { } failure)
            return Fail(125, failure);

        List<string> env = TargetEnvironment(spec.Env, user.Home);
        Native.ResetSignalsForExec();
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
    static string? OwnStandardStreams(uint uid)
    {
        for (int fd = 0; fd <= 2; fd++)
            if (Native.fchown(fd, uid, uint.MaxValue) != 0) // the group stays as it is
                return LastError($"fchown {fd}");
        return null;
    }

    /// <summary>The groups first and the user last, while still allowed to. null on success.</summary>
    static string? SwitchTo(ResolvedUser user)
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
    static string? ChangeDirectory(string cwd) =>
        Native.chdir(cwd) != 0 ? LastError($"working directory {cwd}") : null;

    /// <summary>The spec's environment, with PATH and HOME added if missing.</summary>
    static List<string> TargetEnvironment(IReadOnlyList<string> specified, string home)
    {
        List<string> env = [.. specified];
        if (!env.Any(e => e.StartsWith("PATH=", StringComparison.Ordinal)))
            env.Add("PATH=" + DefaultPath);
        if (!env.Any(e => e.StartsWith("HOME=", StringComparison.Ordinal)))
            env.Add("HOME=" + home);
        return env;
    }

    /// <summary>execvp's search, but with the PATH from the target's environment. Only returns on failure.</summary>
    static int Exec(IReadOnlyList<string> argv, List<string> env)
    {
        string name = argv[0];
        if (name.Contains('/', StringComparison.Ordinal))
        {
            int errno = Native.Exec(name, argv, env);
            return Fail(ExitCodeFor(errno), $"{name}: {Native.ErrnoText(errno)}");
        }

        string path = env.LastOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))?[5..]
            ?? DefaultPath;
        bool sawDenied = false;
        foreach (string dir in path.Split(':'))
        {
            string candidate = (dir.Length == 0 ? "." : dir).TrimEnd('/') + "/" + name;
            int errno = Native.Exec(candidate, argv, env);
            switch (errno)
            {
                case Native.ENOENT or Native.ENOTDIR:
                    continue;
                case Native.EACCES:
                    sawDenied = true;
                    continue;
                default:
                    return Fail(ExitCodeFor(errno), $"{candidate}: {Native.ErrnoText(errno)}");
            }
        }
        return sawDenied
            ? Fail(126, $"{name}: permission denied")
            : Fail(127, $"{name}: command not found");
    }

    static int ExitCodeFor(int errno) => errno is Native.ENOENT or Native.ENOTDIR ? 127 : 126;

    /// <summary>Makes the terminal this session's controlling terminal and fds 0, 1 and 2. null on success.</summary>
    static string? UseTerminal(string path)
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
    static string LastError(string what) => $"{what}: {Native.ErrnoText(Native.Errno)}";

    static string? ReadOrNull(string path)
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

    static int Fail(int code, string message)
    {
        try
        {
            Console.Error.WriteLine($"microvm: {message}");
        }
        catch (IOException) { }
        return code;
    }
}
