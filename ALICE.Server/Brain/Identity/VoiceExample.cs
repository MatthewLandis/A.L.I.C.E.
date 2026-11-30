namespace ALICE.Server.Brain;

// One practice exchange from self.md: what the user says, and how ALICE answers in her voice.
// ChatPipeline sends these as a short practice conversation before the real one: models copy the tone of
// their own earlier replies far more than they follow a description of it.
public record VoiceExample(string User, string Alice)
{
    // The section of self.md (or dewey.md) they come from. Renaming it there means no examples get sent.
    public const string Heading = "## How you sound";
    public const int Max = 6;

    // Reads the "User: ..." / "ALICE: ..." lines under the Heading, up to the next "## " section.
    // A reply can span several lines; it ends at the next "User:" line.
    // speaker: whose replies they are ("ALICE" in self.md, "DEWEY" in dewey.md). Alice holds that speaker's reply.
    // max: how many to keep (ALICE: Max; DEWEY has more, his model needs them and they cost nothing).
    public static List<VoiceExample> Parse(string? text, string speaker = "ALICE", int max = Max)
    {
        string label = speaker + ":";
        var examples = new List<VoiceExample>();
        if (string.IsNullOrWhiteSpace(text))
            return examples;
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        int start = Array.FindIndex(lines, l => l.TrimStart().StartsWith(Heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
            return examples;

        string? user = null, alice = null;
        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(alice) && examples.Count < max)
                examples.Add(new VoiceExample(user.Trim(), alice.Trim()));
            user = alice = null;
        }
        foreach (string line in lines.Skip(start + 1))
        {
            if (line.StartsWith("## "))
                break;   // the next section
            if (line.StartsWith("User:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                user = line[5..];
            }
            else if (line.StartsWith(label, StringComparison.OrdinalIgnoreCase) && user is not null)
                alice = line[label.Length..];
            else if (alice is not null)
                alice += "\n" + line;   // a reply can span several lines
            else if (user is not null && line.Trim().Length > 0)
                user += "\n" + line;
        }
        Flush();
        return examples;
    }
}
