using System.Net;
using System.Text.RegularExpressions;

namespace TelegramMailMcp.Integrations;

/// <summary>
/// Extracts readable plain text from a simple HTML message. This is deliberately not a browser:
/// it removes scripts/styles and tags and decodes entities, which is sufficient for model context.
/// </summary>
internal static partial class HtmlText
{
    [GeneratedRegex(@"<(script|style|head)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex InvisibleBlocks();

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/tr|/h[1-6]|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBoundaries();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex HorizontalWhitespace();

    [GeneratedRegex(@"\n[ \t]*\n(?:[ \t]*\n)+")]
    private static partial Regex ExcessBlankLines();

    public static string FromHtml(string html)
    {
        var text = InvisibleBlocks().Replace(html, string.Empty);
        text = BlockBoundaries().Replace(text, "\n");
        text = Tags().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = HorizontalWhitespace().Replace(text, " ");
        text = ExcessBlankLines().Replace(text, "\n\n");
        return text.Trim();
    }
}
