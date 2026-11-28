using System.Text;
using System.Text.Json;

namespace ALICE.Server.Services;

// Runs read_own_files: lists folders and reads text files inside ALICE's own project folder, so she can
// explain herself from what's really there. Read-only. Never leaves the project folder, never follows links,
// and never shows secrets (settings files with API keys), the user's attachments, or build output.
public class SelfFiles(string root)
{
    // The most characters one read returns (about 10k tokens). Longer files continue with start_line.
    public const int MaxChars = 40_000;
    public const int MaxEntries = 200;

    // Folders that are never listed or read.
    private static readonly HashSet<string> BlockedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", ".angular", "node_modules", "bin", "obj", "dist",
        "TestResults", ".alice-uploads",   // .alice-uploads = the user's attachments
    };

    // Only plain text/code files can be read.
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".slnx", ".sln", ".esproj", ".ts", ".js", ".mjs", ".html", ".css", ".scss",
        ".md", ".txt", ".json",
    };

    private readonly string root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);

    public string Run(BinaryData arguments)
    {
        using JsonDocument json = JsonDocument.Parse(arguments);
        string action = json.RootElement.GetProperty("action").GetString() ?? "";
        string path = json.RootElement.GetProperty("path").GetString() ?? "";
        int startLine = json.RootElement.TryGetProperty("start_line", out var s) && s.TryGetInt32(out int n) ? n : 1;
        return action == "list" ? List(path) : Read(path, startLine);
    }

    public string List(string path)
    {
        string? full = Resolve(path, out string? problem);
        if (full is null)
            return problem!;
        if (!Directory.Exists(full))
            return $"There is no folder \"{path}\".";

        var lines = new List<string>();
        var dir = new DirectoryInfo(full);
        foreach (var d in dir.EnumerateDirectories().Where(d => d.LinkTarget is null && !BlockedFolders.Contains(d.Name)).OrderBy(d => d.Name))
            lines.Add(d.Name + "/");
        foreach (var f in dir.EnumerateFiles().Where(f => f.LinkTarget is null && !IsSecret(f.Name)).OrderBy(f => f.Name))
            lines.Add($"{f.Name} ({f.Length:N0} bytes)");

        string shown = Relative(full);
        if (lines.Count == 0)
            return $"{shown}: (empty)";
        string more = lines.Count > MaxEntries ? $"\n…and {lines.Count - MaxEntries} more" : "";
        return $"{shown}:\n" + string.Join("\n", lines.Take(MaxEntries)) + more;
    }

    public string Read(string path, int startLine = 1)
    {
        string? full = Resolve(path, out string? problem);
        if (full is null)
            return problem!;
        if (Directory.Exists(full))
            return $"\"{path}\" is a folder; use list.";
        var file = new FileInfo(full);
        if (!file.Exists)
            return $"There is no file \"{path}\".";
        if (file.LinkTarget is not null)
            return $"\"{path}\" is a link, which can't be read.";
        if (IsSecret(file.Name))
            return $"\"{path}\" can't be read: it may contain keys or passwords.";
        if (!TextExtensions.Contains(file.Extension))
            return $"\"{path}\" isn't a text file that can be read.";

        string[] all = File.ReadAllLines(full);
        int first = Math.Max(1, startLine);
        if (first > all.Length)
            return $"{Relative(full)} has only {all.Length} lines.";

        var text = new StringBuilder();
        int line = first;
        for (; line <= all.Length; line++)
        {
            string next = all[line - 1];
            if (text.Length + next.Length + 1 > MaxChars && line > first)
                break;
            text.Append(next).Append('\n');
        }
        string range = first == 1 && line > all.Length ? $"{all.Length} lines" : $"lines {first}-{line - 1} of {all.Length}";
        string rest = line <= all.Length ? $"\n(cut off: continue with start_line = {line})" : "";
        return $"<file path=\"{Relative(full)}\" {range}>\n{text}</file>{rest}";
    }

    // The full path, or null (with the reason) if it's outside the project or in a blocked folder.
    private string? Resolve(string path, out string? problem)
    {
        problem = null;
        string clean = (path ?? "").Trim().Replace('\\', '/').Trim('/');
        if (Path.IsPathRooted(clean) || clean.Contains(':'))
        {
            problem = "Use a path relative to your project folder, like \"ALICE.Server/Services\".";
            return null;
        }
        string full = Path.GetFullPath(Path.Combine(root, clean));
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            problem = "Only files inside your own project folder can be read.";
            return null;
        }
        // Every folder on the way must be allowed, and none may be a link (it could point anywhere).
        string current = root;
        foreach (string part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar).Where(p => p is not ("" or ".")))
        {
            if (BlockedFolders.Contains(part))
            {
                problem = $"\"{path}\" is off limits (build output, version history, or the user's attachments).";
                return null;
            }
            current = Path.Combine(current, part);
            if (Directory.Exists(current) && new DirectoryInfo(current).LinkTarget is not null)
            {
                problem = $"\"{path}\" goes through a link, which can't be followed.";
                return null;
            }
        }
        return full;
    }

    // Settings and key files: never listed or read.
    public static bool IsSecret(string fileName)
    {
        string name = fileName.ToLowerInvariant();
        return name.StartsWith("appsettings") || name.StartsWith(".env") || name.EndsWith(".env")
            || name.Contains("secret") || name.EndsWith(".pfx") || name.EndsWith(".pem") || name.EndsWith(".key")
            || name.EndsWith(".p12") || name.EndsWith(".user");
    }

    private string Relative(string full)
    {
        string rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        return rel == "." ? "(project folder)" : rel;
    }
}
