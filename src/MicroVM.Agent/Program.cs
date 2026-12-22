using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using MicroVM.Agent;
using MicroVM.Agent.V1;

// /init in every VM. Three modes:
//   /init --exec ...      launcher: becomes a command inside /rootfs (started by the agent itself)
//   /init (PID 1)         the agent: gRPC on vsock (SPEC section 8)
//   /init, with "microvm.shell" on the kernel command line: a shell on the serial console, for debugging
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The agent runs only inside the VM.");
    return 2;
}
if (args.Length > 0 && args[0] == LaunchSpec.Flag)
    return Launcher.Run(args);
return await AgentMain.RunAsync(args);

[SupportedOSPlatform("linux")]
static class AgentMain
{
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            Mounts.SetUpAgent();
            Mounts.SetUpRootfs(Launcher.Root);
            if (
                File.ReadAllText("/proc/cmdline")
                    .Split(' ', StringSplitOptions.TrimEntries)
                    .Contains("microvm.shell")
            )
                return ShellInit.Run();

            AgentState state = new();
            using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(
                PosixSignal.SIGTERM,
                c =>
                {
                    c.Cancel = true;
                    state.BeginShutdown(TimeSpan.FromSeconds(10));
                }
            );

            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new ConsoleLoggerProvider());
            builder.Services.AddGrpc(o =>
            {
                o.MaxReceiveMessageSize = 1024 * 1024;
                o.EnableDetailedErrors = true; // only the host can connect; it should see why a call failed
                o.Interceptors.Add<ErrorInterceptor>();
            });
            builder.Services.AddSingleton(state);
            builder.Services.AddSingleton<IConnectionListenerFactory, VsockListenerFactory>();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(new VsockEndPoint(AgentProtocol.VsockPort), o =>
                    o.Protocols = HttpProtocols.Http2
                );
                k.Limits.Http2.MaxStreamsPerConnection = 1000;
            });

            WebApplication app = builder.Build();
            app.MapGrpcService<GuestAgentService>();
            await app.StartAsync();
            Native.WriteConsole(
                $"microvm-agent: listening on vsock port {AgentProtocol.VsockPort}\n"
            );
            await app.WaitForShutdownAsync();
            ShellInit.Fatal("the agent's server stopped");
            return 1;
        }
        catch (Exception e)
        {
            ShellInit.Fatal(e.ToString());
            return 1;
        }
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
            Fatal(e.Message);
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

        // Make the serial console our controlling terminal, so the shell gets job control and Ctrl+C.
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

        // .NET ignores SIGPIPE and may block signals; neither must leak into the shell.
        Native.ResetAllSignals();
        unsafe
        {
            ulong empty = 0;
            Native.sigprocmask(Native.SIG_SETMASK, &empty, null);
        }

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

    static InvalidOperationException Error(string what)
    {
        int errno = Native.Errno;
        return new InvalidOperationException(
            $"{what} failed: {Native.ErrnoText(errno)} (errno {errno})"
        );
    }

    /// <summary>Report on the console and power off, so the host sees a halt instead of a hang.</summary>
    public static void Fatal(string message)
    {
        Native.WriteConsole($"microvm-init: {message}\nmicrovm-init: powering off\n");
        AgentState.PowerOff();
    }
}
