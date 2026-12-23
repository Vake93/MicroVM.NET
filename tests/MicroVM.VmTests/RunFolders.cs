using System.Net.Sockets;

namespace MicroVM.VmTests;

/// <summary>
/// The library's per-VM folders (sockets), for leak checks. Tests run in parallel and some run VMs in apps they start,
/// so a check also sees other VMs' folders. A folder counts as left behind only if no openvmm runs from it and it is
/// still there after a few seconds.
/// </summary>
internal static class RunFolders
{
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    public static string Root =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "microvm",
            "r"
        );

    public static HashSet<string> Snapshot() =>
        Directory.Exists(Root) ? [.. Directory.GetDirectories(Root)] : [];

    /// <summary>A running openvmm listens on m.sock in its VM's folder.</summary>
    public static bool InUse(string folder)
    {
        string socket = Path.Combine(folder, "m.sock");
        if (!File.Exists(socket))
            return false;
        using Socket s = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            s.Connect(new UnixDomainSocketEndPoint(socket));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public static async Task AssertNoneLeftBehindAsync(HashSet<string> before, CancellationToken ct)
    {
        Stopwatch sw = Stopwatch.StartNew();
        List<string> left;
        while (
            (left = [.. Snapshot().Except(before).Where(f => !InUse(f))]).Count > 0
            && sw.Elapsed < Settle
        )
            await Task.Delay(200, ct);
        Assert.True(
            left.Count == 0,
            $"VM folders left behind (no openvmm runs from them, still there after {Settle.TotalSeconds:F0} s):\n"
                + string.Join('\n', left.Select(Describe))
        );
    }

    /// <summary>When it was made and what it holds, to tell which VM it belonged to.</summary>
    static string Describe(string folder)
    {
        try
        {
            string files = string.Join(
                ", ",
                Directory
                    .GetFiles(folder)
                    .Select(f => $"{Path.GetFileName(f)} {File.GetLastWriteTime(f):HH:mm:ss.fff}")
            );
            return $"{folder} (created {Directory.GetCreationTime(folder):HH:mm:ss.fff}; {files})";
        }
        catch (IOException)
        {
            return $"{folder} (gone while describing it)";
        }
    }

    /// <summary>
    /// Deletes those of <paramref name="wereLive"/> that no openvmm runs from any more: the folders of VMs whose host
    /// process a test killed on purpose, which can't clean up after itself.
    /// </summary>
    public static void DeleteDead(IEnumerable<string> wereLive)
    {
        foreach (string folder in wereLive)
            if (Directory.Exists(folder) && !InUse(folder))
                try
                {
                    Directory.Delete(folder, recursive: true);
                }
                catch (IOException) { }
    }
}
