namespace MicroVM;

/// <summary>
/// Other forms of the calls in <see cref="ILinuxVm"/>, for every implementation of it. The ones that run a command take a
/// token but no options: <c>vm.ExecAsync(["make"], token)</c>. As overloads in the interface they would make
/// <c>new() { User = "app" }</c> ambiguous, which can be a token as well.
/// </summary>
public static class LinuxVmExtensions
{
    /// <summary>
    /// Reads a file in the guest into memory, with a limit of your own instead of 64 MiB. The guest decides how long a
    /// file is, also while it is read.
    /// </summary>
    /// <param name="vm">The VM.</param>
    /// <param name="guestPath">An absolute path, also one in a share.</param>
    /// <param name="maxBytes">The most to accept. A larger file gives a <see cref="LinuxVmException"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <inheritdoc cref="ILinuxVm.ReadFileAsync(string, CancellationToken)" path="/exception"/>
    public static async Task<byte[]> ReadFileAsync(
        this ILinuxVm vm,
        string guestPath,
        int maxBytes,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using GuestFiles.LimitedContent content = new(guestPath, maxBytes);
        await NotNull(vm)
            .ReadFileAsync(guestPath, content, cancellationToken)
            .ConfigureAwait(false);
        return content.ToArray();
    }

    /// <inheritdoc cref="ILinuxVm.ExecAsync"/>
    public static Task<ExecResult> ExecAsync(
        this ILinuxVm vm,
        IReadOnlyList<string> command,
        CancellationToken cancellationToken
    ) => NotNull(vm).ExecAsync(command, null, cancellationToken);

    /// <inheritdoc cref="ILinuxVm.StartProcessAsync"/>
    public static Task<IVmProcess> StartProcessAsync(
        this ILinuxVm vm,
        IReadOnlyList<string> command,
        CancellationToken cancellationToken
    ) => NotNull(vm).StartProcessAsync(command, null, cancellationToken);

    /// <inheritdoc cref="ILinuxVm.RunInteractiveAsync"/>
    public static Task<int> RunInteractiveAsync(
        this ILinuxVm vm,
        IReadOnlyList<string> command,
        CancellationToken cancellationToken
    ) => NotNull(vm).RunInteractiveAsync(command, null, cancellationToken);

    private static ILinuxVm NotNull(ILinuxVm vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return vm;
    }
}
