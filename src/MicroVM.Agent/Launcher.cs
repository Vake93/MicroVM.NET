using System.Runtime.Versioning;

namespace MicroVM.Agent;

/// <summary>
/// Launcher mode (SPEC section 8): runs as a child of the agent and becomes the target command.
/// setsid, chroot, setgroups, setgid, setuid, chdir, reset signals, execve. Exit 127 not found, 126 not executable,
/// 125 setup failed. Never returns on success.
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
            spec = LaunchSpec.Parse(args);
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            return Fail(125, e.Message);
        }

        // Its own session and process group, so the agent can signal everything it starts with kill(-pid).
        Native.setsid();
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

        var cwd = spec.Cwd.Length == 0 ? "/" : spec.Cwd;
        if (Native.chdir(cwd) != 0)
            return Fail(125, $"working directory {cwd}: {Native.ErrnoText(Native.Errno)}");

        var env = new List<string>(spec.Env);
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
        var name = argv[0];
        if (name.Contains('/', StringComparison.Ordinal))
        {
            var errno = Native.Exec(name, argv, env);
            return Fail(ExitCodeFor(errno), $"{name}: {Native.ErrnoText(errno)}");
        }

        var path = env.LastOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))?[5..]
            ?? DefaultPath;
        var sawDenied = false;
        foreach (var dir in path.Split(':'))
        {
            var candidate = (dir.Length == 0 ? "." : dir).TrimEnd('/') + "/" + name;
            var errno = Native.Exec(candidate, argv, env);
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
