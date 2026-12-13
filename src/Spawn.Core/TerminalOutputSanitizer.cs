using System.Globalization;
using System.Text;

namespace Spawn.Core;

/// <summary>
/// Sanitizes C0/DEL/C1 terminal control characters on CLI, log, and JSON diagnostic outputs
/// so untrusted file paths, game titles, or remote error strings cannot inject ANSI/OSC/CSI
/// escape sequences or audible BEL characters into terminals.
/// </summary>
public static class TerminalOutputSanitizer
{
    /// <summary>
    /// Escapes C0 (<c>U+0000..U+001F</c>), DEL (<c>U+007F</c>), and C1 (<c>U+0080..U+009F</c>)
    /// control characters as lowercase <c>\uXXXX</c> sequences.
    /// </summary>
    /// <param name="value">Raw input string.</param>
    /// <param name="preserveNewlinesAndTabs">
    /// When <see langword="true"/>, keeps <c>\n</c>, <c>\r</c>, and <c>\t</c> intact for multi-line
    /// CLI/JSON output while still escaping all other C0/DEL/C1 control characters (including ESC and BEL).
    /// </param>
    public static string Sanitize(string? value, bool preserveNewlinesAndTabs = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        int firstControlIndex = -1;
        for (int i = 0; i < value.Length; i++)
        {
            if (IsDisallowedControlChar(value[i], preserveNewlinesAndTabs))
            {
                firstControlIndex = i;
                break;
            }
        }

        if (firstControlIndex < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 16);
        if (firstControlIndex > 0)
        {
            sb.Append(value, 0, firstControlIndex);
        }

        for (int i = firstControlIndex; i < value.Length; i++)
        {
            char ch = value[i];
            if (IsDisallowedControlChar(ch, preserveNewlinesAndTabs))
            {
                sb.Append("\\u");
                sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Sanitizes a single-line diagnostic/error string, escaping line breaks and tabs alongside all C0/DEL/C1 controls.
    /// </summary>
    public static string SanitizeDiagnosticLine(string? value) =>
        Sanitize(value, preserveNewlinesAndTabs: false);

    /// <summary>
    /// Sanitizes serialized CLI JSON diagnostic payloads, preserving formatting whitespace (<c>\n</c>, <c>\r</c>, <c>\t</c>)
    /// while escaping all raw ESC, BEL, NUL, DEL, and 8-bit C1 control sequences (e.g., <c>U+009B</c> CSI).
    /// </summary>
    public static string SanitizeJsonPayload(string? json) =>
        Sanitize(json, preserveNewlinesAndTabs: true);

    private static bool IsDisallowedControlChar(char ch, bool preserveNewlinesAndTabs)
    {
        if (preserveNewlinesAndTabs && (ch == '\n' || ch == '\r' || ch == '\t'))
        {
            return false;
        }

        return ch <= 0x1F || ch == 0x7F || (ch >= 0x80 && ch <= 0x9F);
    }
}
