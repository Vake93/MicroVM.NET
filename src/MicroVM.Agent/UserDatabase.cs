using System.Globalization;

namespace MicroVM.Agent;

/// <summary>A resolved user: what the launcher passes to setgroups, setgid and setuid.</summary>
internal sealed record ResolvedUser(uint Uid, uint Gid, uint[] Groups, string Home);

/// <summary>
/// Resolves a Docker-style user (<c>name</c>, <c>uid</c>, <c>name:group</c>, <c>uid:gid</c>) from an image's
/// /etc/passwd and /etc/group, following the rules runc uses. Pure code, so it is unit-tested on any OS.
/// </summary>
internal static class UserDatabase
{
    /// <summary>Throws <see cref="ArgumentException"/> with a message for the user when the user or group doesn't exist.</summary>
    public static ResolvedUser Resolve(string spec, string? passwd, string? group)
    {
        List<PasswdEntry> users = ParsePasswd(passwd);
        List<GroupEntry> groups = ParseGroup(group);
        spec = spec.Trim();
        if (spec.Length == 0)
            spec = "0";

        int colon = spec.IndexOf(':', StringComparison.Ordinal);
        string userPart = colon < 0 ? spec : spec[..colon];
        string? groupPart = colon < 0 ? null : spec[(colon + 1)..];
        if (userPart.Length == 0)
            throw new ArgumentException($"User '{spec}' has no user part.");

        (uint uid, PasswdEntry? entry) = FindUser(users, userPart);
        // The primary group comes first.
        uint[] gids = groupPart is { Length: > 0 }
            ? [FindGroupId(groups, groupPart)]
            : DefaultGroupIds(groups, entry);

        string home =
            entry?.Home is { Length: > 0 } h ? h
            : uid == 0 ? "/root"
            : "/";
        return new ResolvedUser(uid, gids[0], gids, home);
    }

    /// <summary>A numeric user need not be in passwd; a named one must be.</summary>
    private static (uint Uid, PasswdEntry? Entry) FindUser(List<PasswdEntry> users, string userPart)
    {
        if (TryUint(userPart, out uint uid))
            return (uid, users.FirstOrDefault(u => u.Uid == uid));
        PasswdEntry entry = users.FirstOrDefault(u => u.Name == userPart)
            ?? throw new ArgumentException($"User '{userPart}' is not in the image's /etc/passwd.");
        return (entry.Uid, entry);
    }

    private static uint FindGroupId(List<GroupEntry> groups, string groupPart)
    {
        if (TryUint(groupPart, out uint gid))
            return gid;
        GroupEntry entry = groups.FirstOrDefault(g => g.Name == groupPart)
            ?? throw new ArgumentException(
                $"Group '{groupPart}' is not in the image's /etc/group."
            );
        return entry.Gid;
    }

    /// <summary>With no group given: the user's own, then every other group that lists them as a member.</summary>
    private static uint[] DefaultGroupIds(List<GroupEntry> groups, PasswdEntry? user)
    {
        if (user is null)
            return [0];
        return
        [
            user.Gid,
            .. groups
                .Where(g => g.Members.Contains(user.Name))
                .Select(g => g.Gid)
                .Where(g => g != user.Gid)
                .Distinct(),
        ];
    }

    private static List<PasswdEntry> ParsePasswd(string? text)
    {
        List<PasswdEntry> result = [];
        foreach (string[] f in Lines(text))
        {
            // name:password:uid:gid:gecos:home:shell
            if (f.Length < 4 || !TryUint(f[2], out uint uid) || !TryUint(f[3], out uint gid))
                continue;
            result.Add(new PasswdEntry(f[0], uid, gid, f.Length > 5 ? f[5] : ""));
        }
        return result;
    }

    private static List<GroupEntry> ParseGroup(string? text)
    {
        List<GroupEntry> result = [];
        foreach (string[] f in Lines(text))
        {
            // name:password:gid:member,member
            if (f.Length < 3 || !TryUint(f[2], out uint gid))
                continue;
            string[] members =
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

    private static IEnumerable<string[]> Lines(string? text)
    {
        if (text is null)
            yield break;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#')
                continue;
            yield return line.Split(':');
        }
    }

    private static bool TryUint(string s, out uint value) =>
        uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private sealed record PasswdEntry(string Name, uint Uid, uint Gid, string Home);

    private sealed record GroupEntry(string Name, uint Gid, string[] Members);
}
