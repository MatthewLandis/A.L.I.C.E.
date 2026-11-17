using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Data;

namespace ALICE.Server.Controllers;

// Serves the images ALICE created, straight from Postgres. e.g. GET /api/images/4
[ApiController]
[Route("api/images")]
public class ImagesController(AliceDbContext db) : ControllerBase
{
    // {id:int} means only whole numbers are accepted, e.g. /api/images/4
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        Image? image = await db.Images.FindAsync(id);   // SELECT * FROM "Images" WHERE "Id" = 4
        if (image is null)
            return NotFound();

        // Send the stored bytes back as a file the browser can display.
        return File(image.Data, image.ContentType);
    }
}
