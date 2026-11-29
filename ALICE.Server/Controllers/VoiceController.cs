using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ALICE.Server.Brain;
using ALICE.Server.Data;
using ALICE.Server.Services;

namespace ALICE.Server.Controllers;

public record VoiceMarkRequest(string Kind, string? Text = null);
public record VoiceCounts(int Approved, int Rewritten);
public record VoicePromptExample(string User, string Alice);
public record VoicePrompt(string System, string ExamplesNote, List<VoicePromptExample> Examples);

// Your 👍 / ✏️ on ALICE's replies, and the export stage 2 training reads (see Brain/Voice/VoiceTraining.cs).
[ApiController]
[Route("api/voice")]
public class VoiceController(AliceDbContext db, Callosum callosum) : ControllerBase
{
    // GET /api/voice → how many replies you've marked so far.
    [HttpGet]
    public async Task<VoiceCounts> Counts()
    {
        var (approved, rewritten) = await new VoiceTraining(db).Counts();
        return new VoiceCounts(approved, rewritten);
    }

    // PUT /api/voice/42  { "kind": "approved" }  or  { "kind": "rewritten", "text": "…" }
    // Marks reply 42 (replacing an earlier mark on it).
    [HttpPut("{messageId:int}")]
    public async Task<IActionResult> Mark(int messageId, VoiceMarkRequest request)
    {
        Message? reply = await db.Messages.Include(m => m.VoiceMark).FirstOrDefaultAsync(m => m.Id == messageId);
        if (reply is null)
            return NotFound();
        string? text = request.Kind == VoiceMark.Rewritten ? request.Text?.Trim() : null;
        if (VoiceTraining.Refusal(reply, request.Kind, text) is string problem)
            return BadRequest(problem);

        VoiceMark mark = reply.VoiceMark ?? new VoiceMark { MessageId = reply.Id };
        mark.Kind = request.Kind;
        mark.Text = text;
        mark.UpdatedAt = DateTime.UtcNow;
        if (reply.VoiceMark is null)
            db.VoiceMarks.Add(mark);
        await db.SaveChangesAsync();
        return NoContent();
    }

    // DELETE /api/voice/42 → removes your mark from reply 42.
    [HttpDelete("{messageId:int}")]
    public async Task<IActionResult> Unmark(int messageId)
    {
        VoiceMark? mark = await db.VoiceMarks.FirstOrDefaultAsync(v => v.MessageId == messageId);
        if (mark is not null)
        {
            db.VoiceMarks.Remove(mark);
            await db.SaveChangesAsync();
        }
        return NoContent();
    }

    // GET /api/voice/prompt → what her own model is sent with Ollama:SendIdentity on: core.md + tool rules + self.md
    // as the system prompt, and self.md's practice exchanges right after the reference data (ChatPipeline).
    // prepare_stage2.py frames every training conversation with it, so she trains on exactly what she'll get.
    [HttpGet("prompt")]
    public VoicePrompt Prompt() => new(callosum.OwnModelText, ChatPipeline.VoiceExamplesNote,
        callosum.VoiceExamples.Select(e => new VoicePromptExample(e.User, e.Alice)).ToList());

    // GET /api/voice/export → every marked reply as a training conversation, one JSON per line (stage2.jsonl).
    // Read by training/prepare_stage2.py.
    [HttpGet("export")]
    public async Task<IActionResult> Export()
    {
        var lines = (await new VoiceTraining(db).Export()).Select(e => e.ToJsonString());
        return File(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"), "application/x-ndjson", "stage2.jsonl");
    }
}
