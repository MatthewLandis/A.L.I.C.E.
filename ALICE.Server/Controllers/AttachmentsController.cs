using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

// Serves the files you attached, e.g. GET /api/attachments/4 (shown as thumbnails and links in the chat).
[ApiController]
[Route("api/attachments")]
public class AttachmentsController(AliceDbContext db) : ControllerBase
{
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        Attachment? file = await db.Attachments.FindAsync(id);
        if (file is null)
            return NotFound();

        // Images open in the browser; other files download with their own name.
        return file.ContentType.StartsWith("image/")
            ? File(file.Data, file.ContentType)
            : File(file.Data, file.ContentType, file.FileName);
    }
}
