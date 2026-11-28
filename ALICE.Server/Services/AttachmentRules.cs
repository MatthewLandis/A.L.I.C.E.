namespace ALICE.Server.Services;

// What you can attach, and how ALICE reads it. Plain rules (no database, no OpenAI), easy to test.
//   Image → ALICE sees the picture.        PDF → ALICE reads the document.
//   Text  → the file's text is put into the message (code, notes, CSV, JSON…).
public enum AttachmentKind { Image, Pdf, Text, NotAllowed }

// An attachment as the browser sends it: name, type, and the bytes as base64 text.
public record AttachmentUpload(string Name, string ContentType, string Base64);

public static class AttachmentRules
{
    public const int MaxPerMessage = 5;
    public const int MaxImageBytes = 10 * 1024 * 1024;  // 10 MB
    public const int MaxPdfBytes = 20 * 1024 * 1024;    // 20 MB
    public const int MaxTextBytes = 500 * 1024;         // 500 KB

    private static readonly HashSet<string> ImageTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

    // Text-like files, recognized by their ending (browsers often send these as "application/octet-stream").
    private static readonly HashSet<string> TextEndings =
    [
        ".txt", ".md", ".csv", ".json", ".xml", ".yml", ".yaml", ".log", ".ini", ".toml",
        ".cs", ".ts", ".js", ".html", ".css", ".scss", ".py", ".sql", ".sh", ".ps1", ".csproj", ".slnx",
    ];

    public static AttachmentKind KindOf(string fileName, string contentType)
    {
        string type = contentType.ToLowerInvariant();
        if (ImageTypes.Contains(type)) return AttachmentKind.Image;
        if (type == "application/pdf") return AttachmentKind.Pdf;
        if (type.StartsWith("text/") || TextEndings.Contains(Path.GetExtension(fileName).ToLowerInvariant()))
            return AttachmentKind.Text;
        return AttachmentKind.NotAllowed;
    }

    // Returns null if all attachments are OK, or what's wrong (shown to you as an error).
    public static string? Check(IReadOnlyList<(string Name, string ContentType, int Bytes)> files)
    {
        if (files.Count > MaxPerMessage)
            return $"You can attach at most {MaxPerMessage} files per message.";
        foreach (var (name, type, bytes) in files)
        {
            int limit = KindOf(name, type) switch
            {
                AttachmentKind.Image => MaxImageBytes,
                AttachmentKind.Pdf => MaxPdfBytes,
                AttachmentKind.Text => MaxTextBytes,
                _ => -1,
            };
            if (limit < 0) return $"\"{name}\" can't be attached: only images, PDFs, and text or code files are supported.";
            if (bytes > limit) return $"\"{name}\" is too big (the limit for this kind of file is {limit / 1024 / 1024.0:0.#} MB).";
        }
        return null;
    }

    // A file name that's safe to save on disk: letters, digits, dot, dash, underscore.
    public static string SafeFileName(string name)
    {
        string clean = new(Path.GetFileName(name).Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());
        return clean.Trim('.').Length == 0 ? "file" : clean[..Math.Min(clean.Length, 80)];
    }
}
