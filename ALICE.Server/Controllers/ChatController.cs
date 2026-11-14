using Microsoft.AspNetCore.Mvc;
using OpenAI.Chat;
using ALICE.Server.Prompts;

namespace ALICE.Server.Controllers;

public record ChatRequest(string Message);
public record ChatResponse(string Reply);

[ApiController]
[Route("api/[controller]")]
public class ChatController(ChatClient client) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<ChatResponse>> Post(ChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest("Message is required.");

        List<ChatMessage> messages =
        [
            new SystemChatMessage(ALICEPersonality.EmotionalMatrix),
            new UserChatMessage(request.Message),
        ];

        ChatCompletion completion = await client.CompleteChatAsync(messages);
        return Ok(new ChatResponse(completion.Content[0].Text));
    }
}