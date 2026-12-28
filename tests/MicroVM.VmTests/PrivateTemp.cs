namespace MicroVM.VmTests;

/// <summary>
/// A temp folder for this process and the ones it starts, until disposed. Files that other programs (a browser) write
/// to the user's temp folder then don't count as leaks.
/// </summary>
internal sealed class PrivateTemp : IDisposable
{
    private static readonly string[] s_variables = OperatingSystem.IsWindows()
        ? ["TMP", "TEMP"]
        : ["TMPDIR"];

    private readonly string?[] _before =
    [
        .. s_variables.Select(Environment.GetEnvironmentVariable),
    ];
    private readonly string _folder = Directory
        .CreateTempSubdirectory("microvm-leaktest-")
        .FullName;

    public PrivateTemp()
    {
        foreach (string variable in s_variables)
            Environment.SetEnvironmentVariable(variable, _folder);
        Assert.Equal(_folder, Path.TrimEndingDirectorySeparator(Path.GetTempPath()));
    }

    public void AssertEmpty()
    {
        FileSystemInfo[] left = new DirectoryInfo(_folder).GetFileSystemInfos();
        Assert.True(
            left.Length == 0,
            "Temp files left behind:\n"
                + string.Join(
                    '\n',
                    left.Select(f => $"{f.FullName} (created {f.CreationTime:HH:mm:ss.fff})")
                )
        );
    }

    public void Dispose()
    {
        foreach ((string variable, string? value) in s_variables.Zip(_before))
            Environment.SetEnvironmentVariable(variable, value);
        Directory.Delete(_folder, recursive: true);
    }
}
