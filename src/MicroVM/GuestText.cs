using System.Text.RegularExpressions;

namespace MicroVM;

/// <summary>Makes text that a guest wrote safe to print.</summary>
public static partial class GuestText
{
    /// <summary>
    /// Removes terminal escape sequences (colours, cursor movement, window titles) and replaces other control characters
    /// with '?'. Keeps tabs, and turns every line end into '\n'. Use it before writing process output or
    /// <see cref="VmFailedException.ConsoleTail"/> to a terminal or a log. The text can still hold forged lines.
    /// </summary>
    public static string Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Unsafe()
            .Replace(text, m =>
                m.ValueSpan[0] switch
                {
                    '\r' => "\n",
                    '\e' when m.Length > 1 => "",
                    _ => "?",
                }
            );
    }

    // In order: a line end; CSI, OSC and shorter escape sequences, or a lone ESC; any other control character.
    [GeneratedRegex(
        @"\r+\n?|\e(?:\[[0-?]*[ -/]*[@-~]|\][^\a\e]*(?:\a|\e\\)|[ -/]*[0-~])?|[\p{Cc}-[\t\n]]",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Unsafe();
}
