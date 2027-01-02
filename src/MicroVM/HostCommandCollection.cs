namespace MicroVM;

/// <summary>
/// Functions of this app that programs in the guest can run as commands. Each has a name and returns text, which becomes
/// the command's output, or an exit code, or nothing:
/// <code>
/// HostCommands =
/// {
///     { "get-price", "Prints a price. Usage: get-price ITEM", async (call, ct) =>
///         {
///             if (call.Arguments is not [string item])
///                 throw new HostCommandException("Usage: get-price ITEM", exitCode: 2);
///             return await prices.FindAsync(item, ct);
///         }
///     },
///     { "notify", async (call, ct) => { await ui.ShowAsync(string.Join(' ', call.Arguments), ct); } },
/// }
/// </code>
/// A description is what the command prints for <c>--help</c>, so a person or an AI agent can find out how to use it.
/// <para>
/// Every process in the guest can run every command, with any arguments. Up to 64 run at a time in one VM, on several
/// threads; more wait. They can already run before <c>LinuxVm.StartAsync</c> returns, and are cancelled when the guest's
/// program ends or the VM stops.
/// </para>
/// <para>
/// In the guest they are in <c>/run/host/bin</c>, first on the <c>PATH</c>. Use the full path where a login shell or sudo
/// sets another <c>PATH</c>.
/// </para>
/// </summary>
public sealed class HostCommandCollection : IReadOnlyCollection<HostCommand>
{
    private const int MaxNameLength = 64;
    private readonly List<HostCommand> _commands = [];

    public int Count => _commands.Count;

    /// <summary>The text that <paramref name="handler"/> returns is the output, as it is; the exit code is 0.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<string>> handler) =>
        AddText(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task{string}})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task<string>> handler
    ) => AddText(name, Checked(description), handler);

    /// <summary><paramref name="handler"/> returns the exit code, from 0 to 255; anything else becomes 255.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task<int>> handler) =>
        AddExitCode(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task{int}})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task<int>> handler
    ) => AddExitCode(name, Checked(description), handler);

    /// <summary>The exit code is 0 once <paramref name="handler"/> is done.</summary>
    public void Add(string name, Func<IHostCommandCall, CancellationToken, Task> handler) =>
        AddAction(name, null, handler);

    /// <inheritdoc cref="Add(string, Func{IHostCommandCall, CancellationToken, Task})"/>
    public void Add(
        string name,
        string description,
        Func<IHostCommandCall, CancellationToken, Task> handler
    ) => AddAction(name, Checked(description), handler);

    public IEnumerator<HostCommand> GetEnumerator() => _commands.GetEnumerator();

    internal HostCommandCollection Copy()
    {
        HostCommandCollection copy = [];
        copy._commands.AddRange(_commands);
        return copy;
    }

    private static string Checked(string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        return description;
    }

    private void AddText(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<string>> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
            (0, await handler(call, ct).ConfigureAwait(false) ?? "")
        );
    }

    private void AddExitCode(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<int>> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
            (await handler(call, ct).ConfigureAwait(false), "")
        );
    }

    private void AddAction(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task> handler
    )
    {
        ArgumentNullException.ThrowIfNull(handler);
        Add(name, description, async (call, ct) =>
        {
            await handler(call, ct).ConfigureAwait(false);
            return (0, "");
        });
    }

    private void Add(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<(int ExitCode, string Output)>> handler
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (
            name.Length > MaxNameLength
            || !(char.IsAsciiLetterOrDigit(name[0]) || name[0] == '_')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        )
            throw new ArgumentException(
                $"'{name}' can't be the name of a host command. Use up to {MaxNameLength} letters, digits, '-', '_' and '.', and start with a letter, a digit or '_'.",
                nameof(name)
            );
        if (_commands.Any(c => c.Name == name))
            throw new ArgumentException($"There is already a host command '{name}'.", nameof(name));
        _commands.Add(new HostCommand(name, description, handler));
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
        GetEnumerator();
}

/// <summary>An entry of a <see cref="HostCommandCollection"/>.</summary>
public sealed class HostCommand
{
    internal HostCommand(
        string name,
        string? description,
        Func<IHostCommandCall, CancellationToken, Task<(int ExitCode, string Output)>> handler
    )
    {
        Name = name;
        Description = description;
        Handler = handler;
    }

    public string Name { get; }

    /// <summary>What <c>--help</c> prints. null = <c>--help</c> is an argument like any other.</summary>
    public string? Description { get; }

    internal Func<
        IHostCommandCall,
        CancellationToken,
        Task<(int ExitCode, string Output)>
    > Handler { get; }
}

/// <summary>
/// A host command that a program in the guest runs. Everything in it comes from the guest. Later versions may add members.
/// </summary>
public interface IHostCommandCall
{
    string Name { get; }

    /// <summary>Without the name.</summary>
    IReadOnlyList<string> Arguments { get; }

    /// <summary>Where the command was run: a path in the guest.</summary>
    string WorkingDirectory { get; }

    /// <summary>
    /// What is piped to the command. It stays with the script that runs the command until you read here.
    /// </summary>
    Stream StandardInput { get; }

    /// <summary>Each write reaches the guest at once. Returned text comes after it.</summary>
    Stream StandardOutput { get; }

    Stream StandardError { get; }

    /// <summary>
    /// All of <see cref="StandardInput"/> as UTF-8 text. Above 16 MiB it throws a <see cref="HostCommandException"/>;
    /// read the stream for more.
    /// </summary>
    Task<string> ReadInputAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Throw it from a host command to make it fail with this message, which the guest sees on standard error. Any other
/// exception gives exit code 1 and says nothing about itself in the guest: its details go to
/// <see cref="System.Diagnostics.Trace"/>.
/// </summary>
public sealed class HostCommandException(string message, int exitCode = 1) : Exception(message)
{
    /// <summary>From 1 to 255.</summary>
    public int ExitCode { get; } =
        exitCode is >= 1 and <= 255
            ? exitCode
            : throw new ArgumentOutOfRangeException(
                nameof(exitCode),
                exitCode,
                "A failed command's exit code is from 1 to 255."
            );
}
