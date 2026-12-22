using MicroVM.Agent.V1;

namespace MicroVM;

/// <summary>Builds Exec requests from the image config and the caller's options (SPEC section 8, "Environment").</summary>
internal static class ExecRequests
{
    /// <summary>The image's own process, or null when <see cref="LinuxVmOptions.Command"/> is empty.</summary>
    public static ExecStart? ForMain(ImageRuntimeConfig? image, LinuxVmOptions options)
    {
        List<string> argv;
        if (options.Command is null)
        {
            argv = [.. image?.Entrypoint ?? [], .. image?.Cmd ?? []];
            if (argv.Count == 0)
                throw new LinuxVmException(
                    "The image has no Entrypoint or Cmd. Set LinuxVmOptions.Command, or set it to an empty list to start no main process."
                );
        }
        else
        {
            if (options.Command.Count == 0)
                return null;
            argv = [.. options.Command];
        }
        return Build(argv, image, options, null, null, null);
    }

    /// <summary>A process started later. Like `docker exec`: the image's and the VM's environment, user and directory, overridden by the call.</summary>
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
        return Build(
            [.. exec.Command],
            image,
            options,
            exec.Environment,
            exec.WorkingDirectory,
            exec.User
        );
    }

    static ExecStart Build(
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

        foreach (string entry in image?.Env ?? [])
        {
            int eq = entry.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
                start.Env[entry[..eq]] = entry[(eq + 1)..];
        }
        foreach (IDictionary<string, string>? source in new[] { options.Environment, execEnv })
        {
            if (source is null)
                continue;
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
                start.Env[k] = v;
            }
        }
        if (start.Cwd.Length > 0 && start.Cwd[0] != '/')
            throw new ArgumentException(
                $"The working directory '{start.Cwd}' must be an absolute path."
            );
        return start;
    }
}
