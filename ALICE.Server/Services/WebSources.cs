using System.Text;
using System.Text.RegularExpressions;

namespace ALICE.Server.Services;

public record WebSource(string Url, string Title);

// Clickable sources for replies that used web search. (OpenAI requires clickable citations.)
// She only sees and writes numbers like [1]; our server adds the real links, so she can't get them wrong.
public static partial class WebSources
{
    private const string Heading = "\n\n**Sources:**\n";

    // Replaces each citation in OpenAI's answer with its source number, e.g. " [2]".
    // New sources are added to the list; a page that's already in it keeps its number.
    public static string Number(string text, IEnumerable<WebCitation> citations, List<WebSource> sources)
    {
        Rune[] runes = text.EnumerateRunes().ToArray();
        var result = new StringBuilder();
        int position = 0;
        foreach (WebCitation c in citations.OrderBy(c => c.Start).ThenBy(c => c.End))
        {
            int index = sources.FindIndex(s => s.Url == c.Url);
            if (index < 0)
            {
                sources.Add(new(c.Url, c.Title));
                index = sources.Count - 1;
            }
            // Odd positions: keep the text as it is, and add the number where we are.
            bool valid = c.Start >= position && c.End >= c.Start && c.End <= runes.Length;
            if (valid)
            {
                Append(result, runes, position, c.Start);
                position = c.End;
            }
            result.Append($" [{index + 1}]");
        }
        Append(result, runes, position, runes.Length);
        return result.ToString().Trim();
    }

    private static void Append(StringBuilder result, Rune[] runes, int from, int to)
    {
        for (int i = from; i < to; i++)
            result.Append(runes[i].ToString());
    }

    // Her reply with its source links. The "[1]: <address>" lines at the end aren't shown:
    // they're Markdown that turns every [1] in her reply into a link.
    public static string AddTo(string reply, IReadOnlyList<WebSource> sources)
    {
        if (sources.Count == 0)
            return reply;

        reply = OwnDefinition().Replace(reply, "");                 // a "[1]: address" line of her own
        reply = OwnLink().Replace(reply, "[$1]");                   // "[1](address)": she may have made it up
        reply = NumberList().Replace(reply, m =>                    // "[1, 2]" → "[1] [2]"
            string.Join(" ", m.Groups[1].Value.Split(',').Select(n => $"[{n.Trim()}]")));
        reply = reply.Replace("][", "] [").TrimEnd();               // "[1][2]" would become one link

        // She left all the numbers out: put them at the end of her reply.
        if (!Enumerable.Range(1, sources.Count).Any(n => reply.Contains($"[{n}]")))
            reply += " " + string.Join(" ", Enumerable.Range(1, sources.Count).Select(n => $"[{n}]"));

        var text = new StringBuilder(reply).Append(Heading);
        for (int i = 0; i < sources.Count; i++)
            text.Append($"\n{i + 1}. [{Label(sources[i])}](<{Address(sources[i])}>)");
        text.Append('\n');
        for (int i = 0; i < sources.Count; i++)
            text.Append($"\n[{i + 1}]: <{Address(sources[i])}>");
        return text.ToString();
    }

    // Her reply without the links our server added. She and her voice training get this version,
    // so she doesn't learn to write source lists of her own.
    public static string Remove(string reply)
    {
        int start = reply.LastIndexOf(Heading, StringComparison.Ordinal);
        return start >= 0 && reply.IndexOf("\n[1]: <", start, StringComparison.Ordinal) > start ? reply[..start] : reply;
    }

    // Titles come from web pages, so anything that could act as Markdown or HTML is taken out.
    private static string Label(WebSource source)
    {
        string title = Regex.Replace(Regex.Replace(source.Title, @"[\[\]\\`*_<>!&]", ""), @"\s+", " ").Trim();
        if (title.Length == 0)
            title = new Uri(source.Url).Host;
        return title.Length > 100 ? title[..100].TrimEnd() + "…" : title;
    }

    private static string Address(WebSource source) =>
        source.Url.Replace("<", "%3C").Replace(">", "%3E").Replace("\\", "%5C");

    [GeneratedRegex(@"^[ \t]*\[\d+\]:.*$\n?", RegexOptions.Multiline)]
    private static partial Regex OwnDefinition();
    [GeneratedRegex(@"\[(\d+)\]\([^)\n]*\)")]
    private static partial Regex OwnLink();
    [GeneratedRegex(@"\[(\d+(?:\s*,\s*\d+)+)\]")]
    private static partial Regex NumberList();
}
