using System.Globalization;

namespace MicroVM.Agent;

/// <summary>
/// The command that a <see cref="Helper"/> becomes. Terminal is the pty to use as controlling terminal and stdio; "" for
/// none.
/// </summary>
internal sealed record LaunchSpec(
    string User,
    string Cwd,
    string Terminal,
    IReadOnlyList<string> Env,
    IReadOnlyList<string> Argv
)
{
    internal static LaunchSpec Parse(string text)
    {
        string[] fields = text.Split('\0');
        int i = 0;
        string Next() =>
            i < fields.Length
                ? fields[i++]
                : throw new ArgumentException("The launch task is truncated.");
        string user = Next();
        string cwd = Next();
        string terminal = Next();
        List<string> env = [];
        for (int n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            env.Add(Next());
        List<string> argv = [];
        for (int n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            argv.Add(Next());
        if (i != fields.Length)
            throw new ArgumentException("The launch task has extra items.");
        if (argv.Count == 0 || argv[0].Length == 0)
            throw new ArgumentException("No command given.");
        return new LaunchSpec(user, cwd, terminal, env, argv);
    }

    /// <summary>user, cwd, terminal, env count, env..., argc, argv..., separated by NUL, which none can contain.</summary>
    internal string Serialize() =>
        string.Join(
            '\0',
            [
                User,
                Cwd,
                Terminal,
                Env.Count.ToString(CultureInfo.InvariantCulture),
                .. Env,
                Argv.Count.ToString(CultureInfo.InvariantCulture),
                .. Argv,
            ]
        );
}
