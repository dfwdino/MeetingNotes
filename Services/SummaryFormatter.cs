using System.Text.RegularExpressions;

namespace MeetingNotes.Services;

public enum SummaryKind { Note, Section, Actions, Decisions }

public record SummarySection(string Title, string Body, SummaryKind Kind);

/// <summary>
/// Splits an AI summary (loose markdown) into titled sections for display.
/// The stored summary is never changed - this only affects how it is shown.
/// </summary>
public static partial class SummaryFormatter
{
    // "## Title", "**Title**", "**Title:**", "1. **Title:**" or a short line ending in a colon
    [GeneratedRegex(@"^(?:#{1,6}\s*(?<t>.+?)\s*#*|(?:\d+\.\s*)?\*\*(?<t>[^*]+?)\*\*:?|(?<t>[A-Z][A-Za-z '’&/\-]{2,40}):)$")]
    private static partial Regex HeadingRegex();

    // "**Overview:** text on the same line" - only for words that are clearly section names,
    // so that "**Alex:** send the report" stays an ordinary line.
    [GeneratedRegex(@"^(?:\d+\.\s*)?\*\*(?<t>[^*]*(?:Overview|Summary|Action|Decision|Follow|Attitude|Tone|Next)[^*]*?):?\*\*:?\s+(?<b>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHeadingRegex();

    // "2. Action Items:" or "1. Overview: text" without any bold - numbered section names only
    [GeneratedRegex(@"^\d+\.\s*(?<t>[^*:]{0,30}?(?:Overview|Summary|Action|Decision|Follow|Attitude|Tone|Next)[^*:]{0,20}):(?:\s+(?<b>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberedHeadingRegex();

    [GeneratedRegex(@"^[*\-•+]\s+")]
    private static partial Regex BulletRegex();

    public static List<SummarySection> Parse(string? text)
    {
        List<SummarySection> sections = [];
        if (string.IsNullOrWhiteSpace(text)) return sections;

        var title = string.Empty;
        List<string> body = [];

        void Flush()
        {
            // A heading with nothing under it (such as "Here's the analysis:") gets no card
            if (body.Count > 0)
                sections.Add(new SummarySection(title, string.Join('\n', body), KindOf(title)));
            body.Clear();
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            var inline = InlineHeadingRegex().Match(line);
            if (!inline.Success) inline = NumberedHeadingRegex().Match(line);
            var heading = inline.Success ? inline : HeadingRegex().Match(line);
            if (heading.Success)
            {
                Flush();
                title = heading.Groups["t"].Value.Replace("**", "").Trim().TrimEnd(':');
                if (inline.Groups["b"].Success) body.Add(Clean(inline.Groups["b"].Value));
                continue;
            }

            var indented = raw.StartsWith("  ", StringComparison.Ordinal) || raw.StartsWith('\t');
            body.Add((indented && BulletRegex().IsMatch(line) ? "    " : "") + Clean(line));
        }

        Flush();
        return sections;
    }

    private static string Clean(string line) =>
        BulletRegex().Replace(line, "•  ").Replace("**", "");

    private static SummaryKind KindOf(string title) => title switch
    {
        "" => SummaryKind.Note,
        _ when title.Contains("Action", StringComparison.OrdinalIgnoreCase) => SummaryKind.Actions,
        _ when title.Contains("Decision", StringComparison.OrdinalIgnoreCase) => SummaryKind.Decisions,
        _ => SummaryKind.Section
    };
}
