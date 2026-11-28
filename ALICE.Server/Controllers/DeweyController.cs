using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Brain;

namespace ALICE.Server.Controllers;

// approve: true = do it, false = Skip (don't show again). text: the fact as you edited it.
// choice: which button, on cards with several (see DeweyFixes.Answer).
public record FindingAnswer(bool Approve, string? Text = null, string? Choice = null);

// D.E.W.E.Y.'s cards (Brain/Dewey/DeweyFixes.cs).
[ApiController]
[Route("api/dewey")]
public class DeweyController(DeweyFixes fixes, DeweyNightly nightly) : ControllerBase
{
    // GET /api/dewey/waiting → { "chatId": 170, "waiting": 3 }: open cards in his latest daily report
    // (the marker on the D.E.W.E.Y. button). chatId is null until his first nightly report.
    [HttpGet("waiting")]
    public async Task<object> Waiting()
    {
        var (chatId, waiting) = await nightly.Waiting();
        return new { chatId, waiting };
    }

    // POST /api/dewey/findings/{his reply's id}/{card id}  { "approve": true }  → the card as it is now
    [HttpPost("findings/{messageId:int}/{findingId}")]
    public async Task<ActionResult<Finding>> Answer(int messageId, string findingId, FindingAnswer answer)
    {
        try
        {
            return Ok(await fixes.Answer(messageId, findingId, answer.Approve, answer.Text, answer.Choice));
        }
        catch (FindingException ex)
        {
            return BadRequest(ex.Message);
        }
    }
}
