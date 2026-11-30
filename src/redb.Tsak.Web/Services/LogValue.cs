namespace redb.Tsak.Web.Services;

/// <summary>
/// A value taken from the request (a node id in the page address) before it goes into a log line. The address is
/// percent-decoded, so <c>%0D%0A</c> would arrive as a real line break and could start a forged log line; the line
/// breaks are written escaped instead (<c>\r</c>, <c>\n</c>, and the Unicode line separators).
/// </summary>
public static class LogValue
{
    /// <summary>The value with its line breaks escaped; an absent value is an empty text.</summary>
    /// <remarks>
    /// Every value goes through the replacements, with no early return for a value without line breaks: a code scanner
    /// (CodeQL's log forging query) takes <see cref="string.Replace(string, string)"/> of a line break as the sanitizer
    /// and cannot see that a guard made the replacement unneeded, so a shortcut path reads as an unsanitized log entry.
    /// A replacement that finds nothing returns the same string without copying it.
    /// </remarks>
    public static string Of(string? value) =>
        value?
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\u0085", "\\u0085")
            .Replace("\u2028", "\\u2028")
            .Replace("\u2029", "\\u2029")
        ?? string.Empty;
}
