using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MicroVM.Agent;

namespace MicroVM.Hosting;

/// <summary>What every host platform does the same way.</summary>
internal static class HostPlatformCommon
{
    /// <summary>OpenVMM's vsock socket in a VM's private directory. For a port the guest dials it adds _ and the port.</summary>
    public const string VsockSocket = "v.sock";

    /// <summary>
    /// What openvmm gets of this app's environment, which can hold secrets. One list for every host; most hosts have only
    /// some of these.
    /// </summary>
    private static readonly string[] s_openVmmVariables =
    [
        "SystemRoot", // Windows sockets don't start without it
        "TEMP",
        "TMP",
        "TMPDIR",
        "LD_LIBRARY_PATH", // where some Linux systems have OpenSSL
        // For debugging
        "OPENVMM_LOG",
        "OPENVMM_LOG_SPANS",
        "OPENVMM_DISABLE_TRACING_RATELIMITS",
        "RUST_BACKTRACE",
        "RUST_LIB_BACKTRACE",
    ];

    private static readonly string s_longestSocketName =
        $"{VsockSocket}_{AgentProtocol.HostVsockPort}";

    /// <summary>Unix socket paths are limited to 108 bytes including the terminator, 104 on macOS.</summary>
    private static readonly int s_maxSocketPathBytes = OperatingSystem.IsMacOS() ? 103 : 107;

    /// <summary>
    /// A new directory under <paramref name="root"/> with a short random name, made by <paramref name="create"/>.
    /// <paramref name="tooLongHint"/> ends the message when a socket in it would have too long a path.
    /// </summary>
    public static string CreateUniqueDirectory(
        string root,
        Action<string> create,
        string tooLongHint
    )
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            string dir = Path.Combine(
                root,
                Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))
            );
            if (Directory.Exists(dir))
                continue;
            string socket = Path.Combine(dir, s_longestSocketName);
            int longest = Encoding.UTF8.GetByteCount(socket);
            if (longest > s_maxSocketPathBytes)
                throw new IOException(
                    $"The VM socket path '{socket}' is {longest} bytes, over the limit of {s_maxSocketPathBytes}. {tooLongHint}"
                );
            create(dir);
            return dir;
        }
        throw new IOException($"Could not create a unique directory under '{root}'.");
    }

    /// <summary>A path for a new temporary file.</summary>
    public static string NewTempFilePath(string directory) =>
        Path.Combine(
            directory,
            $"microvm-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}.img"
        );

    public static void SetLength(FileStream file, long size, string directory)
    {
        try
        {
            file.SetLength(size);
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new IOException(
                $"The drive of '{directory}' can't hold a file of {size} bytes.",
                e
            );
        }
    }

    public static IOException NoSparseFiles(string directory, Exception? inner = null) =>
        new(
            $"The drive of '{directory}' can't hold files that grow as they are written (sparse files). Use a folder on a drive that can, such as NTFS on Windows, ext4 on Linux or APFS on macOS.",
            inner
        );

    /// <summary>The full path of a folder on the host. Throws <see cref="ArgumentException"/> if it is empty or invalid.</summary>
    public static string GetFullPath(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
            throw new ArgumentException("The path of the folder is empty.");
        try
        {
            return Path.GetFullPath(hostPath); // relative paths are relative to the current directory
        }
        catch (Exception e)
            when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"'{hostPath}' is not a valid path: {e.Message}", e);
        }
    }

    public static void RequireDirectory(string full)
    {
        if (!Directory.Exists(full))
            throw new ArgumentException(
                File.Exists(full)
                    ? $"'{full}' is a file, not a folder."
                    : $"The folder '{full}' does not exist."
            );
    }

    /// <summary>Removes every environment variable that openvmm doesn't need.</summary>
    public static void LimitEnvironment(ProcessStartInfo startInfo)
    {
        IDictionary<string, string?> environment = startInfo.Environment;
        List<KeyValuePair<string, string?>> kept = [];
        foreach (string name in s_openVmmVariables)
            if (environment.TryGetValue(name, out string? value))
                kept.Add(new(name, value));
        environment.Clear();
        foreach ((string name, string? value) in kept)
            environment[name] = value;
    }

    public static void RequireRedirectedStdin(ProcessStartInfo startInfo)
    {
        if (!startInfo.RedirectStandardInput)
            throw new ArgumentException(
                "openvmm needs a redirected standard input: its end of file is what stops openvmm when this process ends.",
                nameof(startInfo)
            );
    }
}
