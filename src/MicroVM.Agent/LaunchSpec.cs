using System.Globalization;

namespace MicroVM.Agent;

/// <summary>What the agent tells the launcher. Passed as arguments, so the target's environment never becomes the launcher's own.</summary>
internal sealed record LaunchSpec(
    string User,
    string Cwd,
    IReadOnlyList<string> Env,
    IReadOnlyList<string> Argv
)
{
    public const string Flag = "--exec";

    /// <summary>/init --exec &lt;user&gt; &lt;cwd&gt; &lt;env count&gt; env... &lt;argc&gt; argv...</summary>
    public IEnumerable<string> ToArguments()
    {
        yield return Flag;
        yield return User;
        yield return Cwd;
        yield return Env.Count.ToString(CultureInfo.InvariantCulture);
        foreach (var e in Env)
            yield return e;
        yield return Argv.Count.ToString(CultureInfo.InvariantCulture);
        foreach (var a in Argv)
            yield return a;
    }

    public static LaunchSpec Parse(IReadOnlyList<string> args)
    {
        var i = 0;
        string Next() =>
            i < args.Count
                ? args[i++]
                : throw new ArgumentException("Launcher arguments are truncated.");
        if (Next() != Flag)
            throw new ArgumentException("Not launcher arguments.");
        var user = Next();
        var cwd = Next();
        var env = new List<string>();
        for (var n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            env.Add(Next());
        var argv = new List<string>();
        for (var n = int.Parse(Next(), CultureInfo.InvariantCulture); n > 0; n--)
            argv.Add(Next());
        if (i != args.Count)
            throw new ArgumentException("Launcher arguments have extra items.");
        if (argv.Count == 0 || argv[0].Length == 0)
            throw new ArgumentException("No command given.");
        return new LaunchSpec(user, cwd, env, argv);
    }
}
