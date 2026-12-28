namespace MicroVM;

/// <summary>
/// The calls that run a command, with a token but no options: <c>vm.ExecAsync(["make"], token)</c>. As overloads in
/// <see cref="ILinuxVm"/> they would make <c>new() { User = "app" }</c> ambiguous, which can be a token as well.
/// </summary>
public static class LinuxVmExtensions
{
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
