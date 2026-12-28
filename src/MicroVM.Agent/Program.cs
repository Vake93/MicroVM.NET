using System.Net.Sockets;
using MicroVM.Agent;

// /init in every VM. Five modes:
//   /init --exec ...      launcher: becomes a command inside /rootfs (started by the agent itself)
//   /init --read-file ... or --write-file ...: copies one file of the image (also started by the agent)
//   under any other name: a host command, run by a program in the guest
//   /init (PID 1)         the agent: frames on vsock, one connection per call (SPEC section 8)
//   /init, with "microvm.shell" on the kernel command line: a shell on the serial console, for debugging
if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The agent runs only inside the VM.");
    return 2;
}

// First: any argument may be meant for the host command. PID 1 has no /proc yet, and gets null here.
if (Environment.ProcessPath is { } path && path != "/init")
    return HostCommandProgram.Run(Path.GetFileName(path), args);
if (args.Length > 0 && args[0] == LaunchSpec.Flag)
    return Launcher.Run(args);
if (args.Length > 0 && args[0] is FileHelper.ReadFlag or FileHelper.WriteFlag)
    return FileHelper.Run(args);
if (Environment.ProcessId != 1)
{
    Console.Error.WriteLine("This program needs /proc."); // a host command, in a chroot without it
    return 125;
}
return AgentMain.Run();

[SupportedOSPlatform("linux")]
internal static class AgentMain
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
            if (kernelArguments.Contains(AgentProtocol.ShellArgument))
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

            WorkerThreads.Reserve();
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
