namespace MicroVM.Agent;

/// <summary>A resolved user: what the launcher passes to setgroups, setgid and setuid.</summary>
internal sealed record ResolvedUser(uint Uid, uint Gid, uint[] Groups, string Home);

/// <summary>
/// Resolves a Docker-style user (<c>name</c>, <c>uid</c>, <c>name:group</c>, <c>uid:gid</c>) from an image's
/// /etc/passwd and /etc/group, following the rules runc uses. Pure code, so it is unit-tested on any OS.
/// </summary>
internal static class UserDatabase
{
    sealed record PasswdEntry(string Name, uint Uid, uint Gid, string Home);

    sealed record GroupEntry(string Name, uint Gid, string[] Members);

    /// <summary>Throws <see cref="ArgumentException"/> with a message for the user when the user or group doesn't exist.</summary>
    public static ResolvedUser Resolve(string? spec, string? passwd, string? group)
    {
        var users = ParsePasswd(passwd);
        var groups = ParseGroup(group);
        spec = spec?.Trim() ?? "";
        if (spec.Length == 0)
            spec = "0";

        var colon = spec.IndexOf(':', StringComparison.Ordinal);
        var userPart = colon < 0 ? spec : spec[..colon];
        var groupPart = colon < 0 ? null : spec[(colon + 1)..];
        if (userPart.Length == 0)
            throw new ArgumentException($"User '{spec}' has no user part.");

        PasswdEntry? entry;
        uint uid;
        if (
            uint.TryParse(
                userPart,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out uid
            )
        )
        {
            entry = users.FirstOrDefault(u => u.Uid == uid);
        }
        else
        {
            entry = users.FirstOrDefault(u => u.Name == userPart)
                ?? throw new ArgumentException(
                    $"User '{userPart}' is not in the image's /etc/passwd."
                );
            uid = entry.Uid;
        }

        uint gid;
        uint[] supplementary;
        if (groupPart is { Length: > 0 })
        {
            if (
                !uint.TryParse(
                    groupPart,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out gid
                )
            )
            {
                gid = (
                    groups.FirstOrDefault(g => g.Name == groupPart)
                    ?? throw new ArgumentException(
                        $"Group '{groupPart}' is not in the image's /etc/group."
                    )
                ).Gid;
            }
            supplementary = [gid];
        }
        else
        {
            gid = entry?.Gid ?? 0;
            var name = entry?.Name;
            supplementary = name is null
                ? [gid]
                :
                [
                    gid,
                    .. groups
                        .Where(g => g.Members.Contains(name))
                        .Select(g => g.Gid)
                        .Where(g => g != gid)
                        .Distinct(),
                ];
        }

        var home =
            entry?.Home is { Length: > 0 } h ? h
            : uid == 0 ? "/root"
            : "/";
        return new ResolvedUser(uid, gid, supplementary, home);
    }

    static List<PasswdEntry> ParsePasswd(string? text)
    {
        var result = new List<PasswdEntry>();
        foreach (var f in Lines(text))
        {
            // name:password:uid:gid:gecos:home:shell
            if (f.Length < 4 || !TryUint(f[2], out var uid) || !TryUint(f[3], out var gid))
                continue;
            result.Add(new PasswdEntry(f[0], uid, gid, f.Length > 5 ? f[5] : ""));
        }
        return result;
    }

    static List<GroupEntry> ParseGroup(string? text)
    {
        var result = new List<GroupEntry>();
        foreach (var f in Lines(text))
        {
            // name:password:gid:member,member
            if (f.Length < 3 || !TryUint(f[2], out var gid))
                continue;
            var members =
                f.Length > 3
                    ? f[3]
                        .Split(
                            ',',
                            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                        )
                    : [];
            result.Add(new GroupEntry(f[0], gid, members));
        }
        return result;
    }

    static IEnumerable<string[]> Lines(string? text)
    {
        if (text is null)
            yield break;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
                continue;
            yield return line.Split(':');
        }
    }

    static bool TryUint(string s, out uint value) =>
        uint.TryParse(
            s,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out value
        );
}
