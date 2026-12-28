namespace MicroVM.Agent;

/// <summary>Debug mode: replaces itself with the image's shell on the serial console; exiting it powers off.</summary>
[SupportedOSPlatform("linux")]
internal static class ShellInit
{
    public static int Run()
    {
        try
        {
            ExecShell();
            return 1; // not reached
        }
        catch (Exception e)
        {
            AgentMain.Fatal(e.Message);
            return 1;
        }
    }

    private static void ExecShell()
    {
        if (Native.chroot(Launcher.Root) != 0)
            throw Error("chroot /rootfs");
        if (Native.chdir("/") != 0)
            throw Error("chdir /");
        Native.setsid(); // fails with EPERM if already a session leader, which is fine

        TakeConsole();
        Native.ResetSignalsForExec();

        string[] env = ["PATH=" + AgentProtocol.DefaultPath, "HOME=/root", "TERM=linux"];
        foreach (string shell in new[] { "/bin/sh", "/bin/bash", "/busybox/sh" })
        {
            if (!File.Exists(shell))
                continue;
            // PID 1 exiting panics the kernel, so an outer shell stays PID 1 and powers off once the user's shell
            // exits. The power-off runs asynchronously; the loop keeps PID 1 alive until it happens.
            string script =
                $"{shell}; sync 2>/dev/null; echo o > /proc/sysrq-trigger; while :; do :; done";
            int errno = Native.Exec(shell, [shell, "-c", script], env);
            throw new InvalidOperationException(
                $"execve {shell} failed: {Native.ErrnoText(errno)}"
            );
        }
        throw new InvalidOperationException("The image has no shell (/bin/sh).");
    }

    /// <summary>
    /// Makes the serial console our controlling terminal and stdio, so the shell gets job control and Ctrl+C.
    /// </summary>
    private static void TakeConsole()
    {
        int tty = Native.open(Native.SerialConsole, Native.O_RDWR);
        if (tty < 0)
            tty = Native.open("/dev/console", Native.O_RDWR);
        if (tty < 0)
            throw Error("open the console");
        Native.ioctl(tty, Native.TIOCSCTTY, 1);
        for (int fd = 0; fd <= 2; fd++)
            Native.dup2(tty, fd);
        if (tty > 2)
            Native.close(tty);
    }

    private static InvalidOperationException Error(string what)
    {
        int errno = Native.Errno;
        return new InvalidOperationException(
            $"{what} failed: {Native.ErrnoText(errno)} (errno {errno})"
        );
    }
}
