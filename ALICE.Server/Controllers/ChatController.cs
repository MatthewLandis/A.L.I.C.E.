using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ALICE.Server.Services;

namespace ALICE.Server.Controllers;

// The chat endpoint. All the real work happens in Services/ChatPipeline.cs.
[ApiController]
[Route("api/chat")]
public class ChatController(ChatPipeline pipeline, ILogger<ChatController> logger) : ControllerBase
{
    // Room for 5 attachments of up to 20 MB each (base64 text is about a third bigger than the file).
    private const long MaxRequestBytes = 150L * 1024 * 1024;

    // A message needs some text OR at least one attachment (e.g. just a screenshot).
    private static bool IsEmpty(ChatRequest request) =>
        request.AnswerAgainFrom is null // (Edit / Regenerate is checked by AnswerAgain itself)
        && string.IsNullOrWhiteSpace(request.Message) && (request.Attachments?.Count ?? 0) == 0;

    // POST /api/chat/stream → sends ALICE's reply piece by piece as it's written ("server-sent events").
    // The response is a stream of lines like:
    //   data: {"type":"delta","text":"Hel"}
    //   data: {"type":"delta","text":"lo!"}
    //   data: {"type":"done","conversationId":12,"reply":"Hello!","imageUrl":null}
    // While Claude works on a task there are also:
    //   data: {"type":"progress","text":"Running: npm test"}
    //   data: {"type":"approval","id":"…","title":"Edit chat.ts","detail":"- old\n+ new"}
    //   data: {"type":"approval_done","id":"…","approved":true}
    // or, if something went wrong:
    //   data: {"type":"error","message":"..."}
    [HttpPost("stream")]
    [RequestSizeLimit(MaxRequestBytes)]
    public async Task Stream(ChatRequest request)
    {
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";

        if (IsEmpty(request))
        {
            await Send(new { type = "error", message = "Message is required." });
            return;
        }

        try
        {
            ChatResponse result = await pipeline.Handle(
                request,
                onDelta: text => Send(new { type = "delta", text }),
                onEvent: Send,                       // Claude's progress lines and approval cards
                cancel: HttpContext.RequestAborted); // page closed → stop (including Claude)
            await Send(new { type = "done", result.ConversationId, result.Reply, result.ImageUrl, result.UserMessageId,
                result.AliceMessageId, result.OwnModel, result.ClaudeSession });
        }
        catch (ConversationNotFoundException ex)
        {
            await Send(new { type = "error", message = ex.Message });
        }
        catch (Exception ex) when (ex is AttachmentRejectedException or AnswerAgainException)
        {
            await Send(new { type = "error", message = ex.Message });   // e.g. "… is too big"
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // Stopped before ALICE's work could be saved (e.g. right at the start): nothing to report.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Streaming chat failed.");
            await Send(new { type = "error", message = "Something went wrong. Please try again." });
        }
    }

    // Writes one event and pushes it to the browser right away (FlushAsync = don't wait to batch it up).
    // After you press Stop the browser is gone: then there's no one to write to, so it quietly skips.
    private async Task Send(object payload)
    {
        if (HttpContext.RequestAborted.IsCancellationRequested)
            return;
        try
        {
            await Response.WriteAsync("data: " + JsonSerializer.Serialize(payload, JsonOptions) + "\n\n");
            await Response.Body.FlushAsync();
        }
        catch (Exception) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // the browser disconnected while we were writing (Stop): nothing to do
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
