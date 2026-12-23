using System.Globalization;

namespace MicroVM.Agent;

/// <summary>
/// What the agent tells the launcher. Passed as arguments, so the target's environment never becomes the launcher's own.
/// Terminal is the pseudo-terminal to make the controlling terminal and stdin, stdout and stderr; "" for none.
/// </summary>
internal sealed record LaunchSpec(
    string User,
    string Cwd,
    string Terminal,
    IReadOnlyList<string> Env,
    IReadOnlyList<string> Argv
)
{
    public const string Flag = "--exec";

    /// <summary>/init --exec &lt;user&gt; &lt;cwd&gt; &lt;terminal&gt; &lt;env count&gt; env... &lt;argc&gt; argv...</summary>
    public IEnumerable<string> ToArguments()
    {
        yield return Flag;
        yield return User;
        yield return Cwd;
        yield return Terminal;
        yield return Env.Count.ToString(CultureInfo.InvariantCulture);
        foreach (string e in Env)
            yield return e;
        yield return Argv.Count.ToString(CultureInfo.InvariantCulture);
        foreach (string a in Argv)
            yield return a;
    }

    public static LaunchSpec Parse(IReadOnlyList<string> args)
    {
        int i = 0;
        string Next() =>
            i < args.Count
                ? args[i++]
                : throw new ArgumentException("Launcher arguments are truncated.");
        if (Next() != Flag)
            throw new ArgumentException("Not launcher arguments.");
        string user = Next();
        string cwd = Next();
        string terminal = Next();
        List<string> env = [];
        for (int n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            env.Add(Next());
        List<string> argv = [];
        for (int n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            argv.Add(Next());
        if (i != args.Count)
            throw new ArgumentException("Launcher arguments have extra items.");
        if (argv.Count == 0 || argv[0].Length == 0)
            throw new ArgumentException("No command given.");
        return new LaunchSpec(user, cwd, terminal, env, argv);
    }
}
