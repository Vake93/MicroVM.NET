using System.Text;
using MicroVM.Agent;

namespace MicroVM;

/// <summary>Builds Exec requests from the image config and the caller's options (SPEC section 8, "Environment").</summary>
internal static class ExecRequests
{
    /// <summary>
    /// Rejects a command, environment, directory or user the guest can't take, before the image is downloaded. What
    /// comes from the image can still make the whole too large.
    /// </summary>
    public static void Validate(LinuxVmOptions options) =>
        CheckSize(
            Build(
                [.. options.Entrypoint ?? [], .. options.Command ?? []],
                null,
                options,
                null,
                null,
                null
            )
        );

    /// <summary>
    /// The VM's own process, by Docker's rules: the entrypoint, then the command. The image's Cmd belongs to the image's
    /// Entrypoint, so it isn't used with another one. null when <see cref="LinuxVmOptions.StartMainProcess"/> is false.
    /// </summary>
    public static ExecStart? ForMain(ImageRuntimeConfig? image, LinuxVmOptions options)
    {
        if (!options.StartMainProcess)
            return null;
        // [""] in an image means none: a Dockerfile's way to drop the entrypoint of its base image.
        IReadOnlyList<string> entrypoint = options.Entrypoint
            ?? (image?.Entrypoint is null or [""] ? [] : image.Entrypoint);
        IReadOnlyList<string> command = options.Command
            ?? (options.Entrypoint is null ? image?.Cmd : null)
            ?? [];
        List<string> argv = [.. entrypoint, .. command];
        if (argv.Count == 0)
            throw new LinuxVmException(
                "There is no main process to start: the image has no Entrypoint, and there is no Cmd or LinuxVmOptions.Command. Set Command, or set StartMainProcess to false."
            );
        if (string.IsNullOrEmpty(argv[0]))
            throw new LinuxVmException(
                "The main process's name is an empty string. Check the image's Entrypoint and Cmd, or LinuxVmOptions.Command."
            );
        return CheckSize(Build(argv, image, options, null, null, null));
    }

    /// <summary>A process started later, like `docker exec`: inherits the image's and VM's environment, user and directory unless overridden.</summary>
    public static ExecStart ForExec(
        ImageRuntimeConfig? image,
        LinuxVmOptions options,
        ExecOptions exec
    )
    {
        ArgumentNullException.ThrowIfNull(exec);
        if (
            exec.Command is null
            || exec.Command.Count == 0
            || string.IsNullOrEmpty(exec.Command[0])
        )
            throw new ArgumentException(
                "Command must have at least one element, and the first can't be empty.",
                nameof(exec)
            );
        ExecStart start = Build(
            [.. exec.Command],
            image,
            options,
            exec.Environment,
            exec.WorkingDirectory,
            exec.User
        );
        if (exec.Terminal is { } size)
        {
            start.Terminal = ToMessage(size, nameof(exec));
            start.Env.TryAdd("TERM", "xterm-256color");
        }
        return CheckSize(start);
    }

    /// <summary>Here rather than when it is sent, so the caller learns of it before the VM runs for it.</summary>
    private static ExecStart CheckSize(ExecStart start)
    {
        long size = start
            .Argv.Concat(start.Env.Keys)
            .Concat(start.Env.Values)
            .Append(start.Cwd)
            .Append(start.User)
            .Sum(s => sizeof(uint) + (long)Encoding.UTF8.GetByteCount(s));
        if (size > AgentProtocol.MaxPayload - ExecStart.MaxFixedSize)
            throw new ArgumentException(
                $"The command and its environment take {size / 1024} KiB, and the limit is 1 MiB. Pass large input in a file or on standard input."
            );
        return start;
    }

    public static Agent.TerminalSize ToMessage(TerminalSize size, string paramName)
    {
        if (size.Columns is < 1 or > ushort.MaxValue || size.Rows is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(
                paramName,
                size,
                "A terminal's columns and rows must each be from 1 to 65535."
            );
        return new Agent.TerminalSize((uint)size.Columns, (uint)size.Rows);
    }

    private static ExecStart Build(
        List<string> argv,
        ImageRuntimeConfig? image,
        LinuxVmOptions options,
        IDictionary<string, string>? execEnv,
        string? execCwd,
        string? execUser
    )
    {
        ExecStart start = new()
        {
            Cwd = execCwd ?? options.WorkingDirectory ?? image?.WorkingDir ?? "",
            User = execUser ?? options.User ?? image?.User ?? "",
        };
        start.Argv.AddRange(argv);
        // execve would cut an argument off at a NUL.
        if (argv.Append(start.Cwd).Append(start.User).Any(s => s is null || s.Contains('\0')))
            throw new ArgumentException(
                "The command, the working directory or the user has a null item or contains a NUL character."
            );

        // Later ones win: the image's, then the VM's, then this process's.
        foreach (string? entry in image?.Env ?? []) // null if the image's JSON has one
        {
            if (entry?.IndexOf('=', StringComparison.Ordinal) is int eq and > 0)
                start.Env[entry[..eq]] = entry[(eq + 1)..];
        }
        SetVariables(start.Env, options.Environment);
        SetVariables(start.Env, execEnv);
        if (options.HostCommands.Count > 0)
        {
            string path = start.Env.GetValueOrDefault("PATH", AgentProtocol.DefaultPath);
            // Nothing after the colon would mean the working directory.
            start.Env["PATH"] =
                path.Length == 0
                    ? AgentProtocol.HostCommandPath
                    : $"{AgentProtocol.HostCommandPath}:{path}";
        }
        if (start.Cwd.Length > 0 && start.Cwd[0] != '/')
            throw new ArgumentException(
                $"The working directory '{start.Cwd}' must be an absolute path."
            );
        return start;
    }

    /// <summary>Adds the caller's variables, rejecting ones the guest can't hold.</summary>
    private static void SetVariables(
        Dictionary<string, string> env,
        IDictionary<string, string>? source
    )
    {
        if (source is null)
            return;
        foreach ((string? k, string? v) in source)
        {
            if (
                string.IsNullOrEmpty(k)
                || k.Contains('=', StringComparison.Ordinal)
                || k.Contains('\0', StringComparison.Ordinal)
            )
                throw new ArgumentException($"'{k}' is not a valid environment variable name.");
            if (v is null || v.Contains('\0', StringComparison.Ordinal))
                throw new ArgumentException(
                    $"The value of environment variable '{k}' is null or contains a NUL character."
                );
            env[k] = v;
        }
    }
}
