using System.Net.Sockets;
using MicroVM.Agent;

// /init in every VM. Three modes:
//   /init --exec ...      launcher: becomes a command inside /rootfs (started by the agent itself)
//   /init (PID 1)         the agent: frames on vsock, one connection per call (SPEC section 8)
//   /init, with "microvm.shell" on the kernel command line: a shell on the serial console, for debugging
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The agent runs only inside the VM.");
    return 2;
}
if (args.Length > 0 && args[0] == LaunchSpec.Flag)
    return Launcher.Run(args);
return AgentMain.Run();

[SupportedOSPlatform("linux")]
static class AgentMain
{
    public static int Run()
    {
        try
        {
            Mounts.SetUpAgent();
            string[] kernelArguments = File.ReadAllText("/proc/cmdline")
                .Split(' ', StringSplitOptions.TrimEntries);
            Mounts.SetUpRootfs(
                Launcher.Root,
                tempDisk: kernelArguments.Contains(AgentProtocol.TempDiskArgument)
            );
            if (kernelArguments.Contains("microvm.shell"))
                return ShellInit.Run();

            // Each running command takes a few files here.
            if (Native.SetOpenFileLimit(Launcher.MaxOpenFiles, Launcher.MaxOpenFiles) != 0)
                throw new InvalidOperationException(
                    $"Open file limit: {Native.ErrnoText(Native.Errno)}"
                );

            AgentState state = new();
            using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(
                PosixSignal.SIGTERM,
                c =>
                {
                    c.Cancel = true;
                    state.BeginShutdown(TimeSpan.FromSeconds(10));
                }
            );

            GuestAgentService service = new(state);
            int listener = VsockNative.Listen(AgentProtocol.VsockPort);
            // Tells the host that the agent is up. The host sends Configure on this connection.
            Socket host = VsockNative.ConnectToHost(AgentProtocol.HostVsockPort);
            _ = Task.Run(() => service.HandleAsync(host));
            while (true)
            {
                Socket connection = VsockNative.Accept(listener);
                _ = Task.Run(() => service.HandleAsync(connection));
            }
        }
        catch (Exception e)
        {
            Fatal(e.ToString());
            return 1;
        }
    }

    /// <summary>Report on the console and power off, so the host sees a halt instead of a hang.</summary>
    public static void Fatal(string message)
    {
        Native.WriteConsole($"microvm-init: {message}\nmicrovm-init: powering off\n");
        AgentState.PowerOff();
    }
}

/// <summary>Debug mode: replaces itself with the image's shell on the serial console; exiting it powers off.</summary>
[SupportedOSPlatform("linux")]
static class ShellInit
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

    static void ExecShell()
    {
        if (Native.chroot(Launcher.Root) != 0)
            throw Error("chroot /rootfs");
        if (Native.chdir("/") != 0)
            throw Error("chdir /");
        Native.setsid(); // fails with EPERM if already a session leader, which is fine

        TakeConsole();
        Native.ResetSignalsForExec();

        string[] env = ["PATH=" + Launcher.DefaultPath, "HOME=/root", "TERM=linux"];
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
    static void TakeConsole()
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

    static InvalidOperationException Error(string what)
    {
        int errno = Native.Errno;
        return new InvalidOperationException(
            $"{what} failed: {Native.ErrnoText(errno)} (errno {errno})"
        );
    }
}
