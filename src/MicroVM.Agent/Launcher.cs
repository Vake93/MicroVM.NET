namespace MicroVM.Agent;

/// <summary>
/// Launcher mode (SPEC section 8): a child of the agent that becomes the target command, never returning on success.
/// Exit 127 not found, 126 not executable, 125 setup failed.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class Launcher
{
    public const string Root = "/rootfs";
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
        if (spec.Terminal.Length > 0 && UseTerminal(spec.Terminal) is { } failure)
            return Fail(125, failure);
        if (Native.chroot(Root) != 0)
            return Fail(125, $"chroot {Root}: {Native.ErrnoText(Native.Errno)}");
        if (Native.chdir("/") != 0)
            return Fail(125, $"chdir /: {Native.ErrnoText(Native.Errno)}");

        ResolvedUser user;
        try
        {
            user = UserDatabase.Resolve(
                spec.User,
                ReadOrNull("/etc/passwd"),
                ReadOrNull("/etc/group")
            );
        }
        catch (ArgumentException e)
        {
            return Fail(125, e.Message);
        }

        // The pipes, or the terminal, are root's: without this, another user can't open /dev/stdout.
        for (int fd = 0; fd <= 2; fd++)
            if (Native.fchown(fd, user.Uid, uint.MaxValue) != 0) // the group stays as it is
                return Fail(125, $"fchown {fd}: {Native.ErrnoText(Native.Errno)}");

        unsafe
        {
            fixed (uint* groups = user.Groups)
            {
                if (Native.setgroups((nuint)user.Groups.Length, groups) != 0)
                    return Fail(125, $"setgroups: {Native.ErrnoText(Native.Errno)}");
            }
        }
        if (Native.setgid(user.Gid) != 0)
            return Fail(125, $"setgid {user.Gid}: {Native.ErrnoText(Native.Errno)}");
        if (Native.setuid(user.Uid) != 0)
            return Fail(125, $"setuid {user.Uid}: {Native.ErrnoText(Native.Errno)}");

        string cwd = spec.Cwd.Length == 0 ? "/" : spec.Cwd;
        if (Native.chdir(cwd) != 0)
            return Fail(125, $"working directory {cwd}: {Native.ErrnoText(Native.Errno)}");

        List<string> env = [.. spec.Env];
        if (!env.Any(e => e.StartsWith("PATH=", StringComparison.Ordinal)))
            env.Add("PATH=" + DefaultPath);
        if (!env.Any(e => e.StartsWith("HOME=", StringComparison.Ordinal)))
            env.Add("HOME=" + user.Home);

        // .NET ignores SIGPIPE (and more), and execve keeps ignored signals ignored: reset all, and unblock everything.
        Native.ResetAllSignals();
        unsafe
        {
            ulong empty = 0;
            Native.sigprocmask(Native.SIG_SETMASK, &empty, null);
        }

        return Exec(spec.Argv, env);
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
            return $"open {path}: {Native.ErrnoText(Native.Errno)}";
        if (Native.ioctl(fd, Native.TIOCSCTTY, 0) != 0)
            return $"controlling terminal {path}: {Native.ErrnoText(Native.Errno)}";
        for (int target = 0; target <= 2; target++)
            if (Native.dup2(fd, target) < 0)
                return $"dup2 {path}: {Native.ErrnoText(Native.Errno)}";
        if (fd > 2)
            Native.close(fd);
        return null;
    }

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
