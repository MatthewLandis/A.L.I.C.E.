using ALICE.Server.Services;

namespace ALICE.Server.Tests;

public class AttachmentRulesTests
{
    [Theory]
    [InlineData("shot.png", "image/png", AttachmentKind.Image)]
    [InlineData("photo.JPG", "image/jpeg", AttachmentKind.Image)]
    [InlineData("spec.pdf", "application/pdf", AttachmentKind.Pdf)]
    [InlineData("notes.txt", "text/plain", AttachmentKind.Text)]
    [InlineData("chat.ts", "application/octet-stream", AttachmentKind.Text)]   // browsers often send code like this
    [InlineData("Program.cs", "", AttachmentKind.Text)]
    [InlineData("setup.exe", "application/x-msdownload", AttachmentKind.NotAllowed)]
    [InlineData("archive.zip", "application/zip", AttachmentKind.NotAllowed)]
    public void Recognizes_what_can_be_attached(string name, string type, AttachmentKind expected)
    {
        Assert.Equal(expected, AttachmentRules.KindOf(name, type));
    }

    [Fact]
    public void Accepts_normal_attachments()
    {
        Assert.Null(AttachmentRules.Check([("shot.png", "image/png", 2_000_000), ("chat.ts", "", 5_000)]));
    }

    [Fact]
    public void Rejects_too_many_too_big_or_unsupported()
    {
        var six = Enumerable.Repeat(("a.png", "image/png", 10), 6).ToList();
        Assert.Contains("at most 5", AttachmentRules.Check(six));
        Assert.Contains("too big", AttachmentRules.Check([("big.png", "image/png", AttachmentRules.MaxImageBytes + 1)]));
        Assert.Contains("too big", AttachmentRules.Check([("huge.txt", "text/plain", AttachmentRules.MaxTextBytes + 1)]));
        Assert.Contains("can't be attached", AttachmentRules.Check([("x.exe", "application/x-msdownload", 10)]));
    }

    [Theory]
    [InlineData("my screenshot (1).png", "my_screenshot__1_.png")]
    [InlineData("..\\..\\secrets.json", "secrets.json")]   // no sneaking out of the folder
    [InlineData("...", "file")]
    public void Makes_safe_file_names(string name, string expected)
    {
        Assert.Equal(expected, AttachmentRules.SafeFileName(name));
    }
}
