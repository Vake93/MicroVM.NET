using System.Runtime.Versioning;
using MicroVM.Agent;

// M1: temporary shell init. Sets up /rootfs and replaces itself with the image's shell on the serial console.
// M2 replaces this with the gRPC agent (SPEC section 8).
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The agent runs only inside the VM.");
    return 2;
}
return ShellInit.Run();

[SupportedOSPlatform("linux")]
static class ShellInit
{
    const string Root = "/rootfs";

    public static int Run()
    {
        try
        {
            Mounts.SetUpAgent();
            Mounts.SetUpRootfs(Root);
            ExecShell();
            return 1; // not reached
        }
        catch (Exception e)
        {
            Fatal(e.Message);
            return 1;
        }
    }

    static void ExecShell()
    {
        if (Native.chroot(Root) != 0) throw Error("chroot /rootfs");
        if (Native.chdir("/") != 0) throw Error("chdir /");
        Native.setsid(); // fails with EPERM if already a session leader, which is fine

        // Make the serial console our controlling terminal, so the shell gets job control and Ctrl+C.
        var tty = Native.open("/dev/ttyS0", Native.O_RDWR);
        if (tty < 0) tty = Native.open("/dev/console", Native.O_RDWR);
        if (tty < 0) throw Error("open the console");
        Native.ioctl(tty, Native.TIOCSCTTY, 1);
        for (var fd = 0; fd <= 2; fd++) Native.dup2(tty, fd);
        if (tty > 2) Native.close(tty);

        // .NET ignores SIGPIPE and may block signals; neither must leak into the shell.
        Native.signal(Native.SIGPIPE, 0 /* SIG_DFL */);
        unsafe
        {
            ulong empty = 0;
            Native.sigprocmask(Native.SIG_SETMASK, &empty, null);
        }

        string[] env = ["PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "HOME=/root", "TERM=linux"];
        foreach (var shell in new[] { "/bin/sh", "/bin/bash", "/busybox/sh" })
        {
            if (!File.Exists(shell)) continue;
            var errno = Native.Exec(shell, [shell], env);
            throw new InvalidOperationException($"execve {shell} failed: {Native.ErrnoText(errno)}");
        }
        throw new InvalidOperationException("The image has no shell (/bin/sh).");
    }

    static InvalidOperationException Error(string what)
    {
        var errno = Native.Errno;
        return new InvalidOperationException($"{what} failed: {Native.ErrnoText(errno)} (errno {errno})");
    }

    /// <summary>Report on the console and power off, so the host sees a halt instead of a hang.</summary>
    static void Fatal(string message)
    {
        try
        {
            using var console = new StreamWriter("/dev/console");
            console.WriteLine($"microvm-init: {message}");
            console.WriteLine("microvm-init: powering off");
        }
        catch (IOException) { }
        Native.sync();
        Native.reboot(Native.RB_POWER_OFF);
    }
}
