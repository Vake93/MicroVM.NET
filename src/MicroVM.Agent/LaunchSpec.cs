using System.Globalization;
using System.Runtime.Versioning;

namespace MicroVM.Agent;

/// <summary>
/// What the agent tells the launcher, in a file only root can read: any guest user can read a process's arguments, and
/// the environment often holds secrets. Not the launcher's own environment, which would configure its .NET runtime.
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
    /// <summary>/init --exec &lt;file&gt;</summary>
    public const string Flag = "--exec";

    /// <summary>Writes the file, in the agent's own root, which the image can't see. The launcher deletes it.</summary>
    [SupportedOSPlatform("linux")]
    public string Save()
    {
        string path = "/exec-" + Guid.NewGuid().ToString("N");
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using StreamWriter file = new(path, options);
        file.Write(Serialize());
        return path;
    }

    public static LaunchSpec Load(string path)
    {
        string text = File.ReadAllText(path);
        File.Delete(path);
        return Parse(text);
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

    internal static LaunchSpec Parse(string text)
    {
        string[] fields = text.Split('\0');
        int i = 0;
        string Next() =>
            i < fields.Length
                ? fields[i++]
                : throw new ArgumentException("The launch file is truncated.");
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
            throw new ArgumentException("The launch file has extra items.");
        if (argv.Count == 0 || argv[0].Length == 0)
            throw new ArgumentException("No command given.");
        return new LaunchSpec(user, cwd, terminal, env, argv);
    }
}
