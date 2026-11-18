using OpenAI.Responses;

namespace ALICE.Server.Prompts.Tools;

// OpenAI's built-in image generation. Like web search, OpenAI runs it:
// ALICE decides to make an image, and the picture comes back inside the response as bytes.
// Our server saves those bytes in Postgres (the Images table) and gives Angular a link to it.
public static class ImageTools
{
    public static readonly ImageGenerationTool Tool = new()
    {
        Quality = ImageGenerationToolQuality.Medium,          // Low / Medium / High: higher costs more
        OutputFileFormat = ImageGenerationToolOutputFileFormat.Webp, // much smaller than PNG, looks the same
        OutputCompressionFactor = 85,                          // 0-100: lower = smaller file, less detail
    };

    // Tells the browser what kind of file the bytes are.
    public const string ContentType = "image/webp";

    // Added to ALICE's instructions.
    public const string Rules = """
        You can create images. Only do it when the user asks for an image, picture, drawing, or similar,
        because each image costs money. The image is shown to the user right under your reply,
        so just say briefly what you made; do not include links or markdown image tags.
        """;
}
