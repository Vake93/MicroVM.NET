namespace MicroVM.VmTests;

/// <summary>Waiting for something in the guest: in one call, whose shell looks until it is so.</summary>
internal static class GuestWaits
{
    /// <summary>Waits until a shell condition holds, and fails after about <paramref name="seconds"/>.</summary>
    /// <param name="text">For the condition as $TEXT. In the script itself, a search of the processes would find it.</param>
    public static async Task WaitUntilAsync(
        this LinuxVm vm,
        string condition,
        CancellationToken ct,
        int seconds = 10,
        string text = ""
    )
    {
        string script = $$"""
            i=0
            until { {{condition}}; } >/dev/null 2>&1; do
              i=$((i+1))
              if [ $i -gt {{seconds * 20}} ]; then ps -o pid,stat,args; exit 1; fi
              sleep 0.05
            done
            """;
        ExecResult r = await vm.ExecAsync(
            ["sh", "-c", script.ReplaceLineEndings("\n")],
            new ExecOptions { Environment = { ["TEXT"] = text } },
            ct
        );
        Assert.True(
            r.ExitCode == 0,
            $"Not so within {seconds} s: {condition} {text}\n{r.StandardOutput}{r.StandardError}"
        );
    }

    /// <summary>Waits until a server listens on this port.</summary>
    public static Task WaitForListenerAsync(
        this LinuxVm vm,
        int port,
        CancellationToken ct,
        PortProtocol protocol = PortProtocol.Tcp
    )
    {
        string kind = protocol == PortProtocol.Udp ? "u" : "t";
        return vm.WaitUntilAsync($"netstat -ln{kind} | grep -q ':{port} '", ct);
    }

    /// <summary>Waits for a guest process with exactly this command line.</summary>
    public static Task WaitForProcessAsync(this LinuxVm vm, string commandLine) =>
        vm.WaitUntilAsync(
            """ps -o args | awk '$0 == ENVIRON["TEXT"] { found = 1 } END { exit !found }'""",
            VmTest.Timeout(TimeSpan.FromSeconds(60)),
            text: commandLine
        );

    /// <summary>Waits for every guest process whose command line holds <paramref name="args"/> to end.</summary>
    public static Task AssertNoProcessAsync(this LinuxVm vm, string args) =>
        vm.WaitUntilAsync(
            """ps -o args | awk 'index($0, ENVIRON["TEXT"]) { found = 1 } END { exit found }'""",
            VmTest.Timeout(TimeSpan.FromSeconds(60)),
            text: args
        );
}
