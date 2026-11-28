using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

// approve: true = do it, false = Skip. text: the merged fact as you edited it (merge cards only).
public record FindingAnswer(bool Approve, string? Text = null);

// D.E.W.E.Y.'s cards (Brain/Dewey/DeweyFixes.cs).
[ApiController]
[Route("api/dewey")]
public class DeweyController(DeweyFixes fixes) : ControllerBase
{
    // POST /api/dewey/findings/{his reply's id}/{card id}  { "approve": true }  → the card as it is now
    [HttpPost("findings/{messageId:int}/{findingId}")]
    public async Task<ActionResult<Finding>> Answer(int messageId, string findingId, FindingAnswer answer)
    {
        try
        {
            return Ok(await fixes.Answer(messageId, findingId, answer.Approve, answer.Text));
        }
        catch (FindingException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
