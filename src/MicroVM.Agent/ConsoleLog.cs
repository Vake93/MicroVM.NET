using System.Runtime.Versioning;

namespace MicroVM.Agent;

/// <summary>
/// Writes the agent's errors to the serial console, so they reach the host in <c>VmFailedException.ConsoleTail</c>.
/// Errors only: the console is the guest's, and noise there would bury kernel messages.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class ConsoleLoggerProvider : ILoggerProvider
{
    static readonly Lock Gate = new();

    public ILogger CreateLogger(string categoryName) => new ConsoleErrorLogger(categoryName);

    public void Dispose() { }

    public static void Write(string text)
    {
        lock (Gate)
        {
            Native.WriteConsole(text);
        }
    }

    sealed class ConsoleErrorLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (!IsEnabled(logLevel))
                return;
            Write(
                $"microvm-agent: {logLevel} {category}: {formatter(state, exception)}\n{(exception is null ? "" : exception + "\n")}"
            );
        }
    }
}
