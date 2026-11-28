# A.L.I.C.E.

**Autonomous Layered Intelligence Coordination Engine**

A.L.I.C.E. is a personal AI assistant built to pick up a project where you left off. You can ask what you decided in an earlier chat, get Claude’s second opinion on a design, or ask ALICE to remember the decision for next time. The app keeps its own conversation history and long-term memory in PostgreSQL.

## Meet the agents

| Agent | Role |
| --- | --- |
| **A.L.I.C.E.** | Leads the conversation, chooses tools, and brings the results back in her own voice. OpenAI powers her reasoning, web search, and image generation. |
| **Claude** | Reviews ideas, offers a second opinion, and handles coding tasks through a dedicated worker. Changes to ALICE’s own code require user approval. |
| **D.E.W.E.Y.** | The resident organizer, with a particular enthusiasm for putting things in order. Dewey has a dedicated chat for housekeeping and organization. |

## How memory works

ALICE uses three kinds of context to answer a message.

- **Recent messages** preserve the wording of the current exchange so ALICE can follow a correction or a reference to something you just said.
- **Conversation summaries** carry older decisions and unfinished work forward as a thread grows. ALICE reads the running summary alongside the newest 20 messages.
- **Saved memories** carry facts and preferences between chats. You can ask ALICE to remember, update, or forget a detail. PostgreSQL stores these records, and pgvector supports retrieval by meaning.

For example, ask ALICE to remember that you prefer TypeScript for frontend examples. That preference can carry into a new chat. If you want the reasoning behind a particular design decision, ask her to search the earlier conversation.

## Project structure

| Component | Technology | Responsibility |
| --- | --- | --- |
| `alice.client` | Angular · TypeScript | Chat interface, agent switching, conversation history, and memory management. |
| `ALICE.Server` | ASP.NET Core · C# | Assembles conversation context, calls model APIs, runs tools, and coordinates the coding worker. |
| `alice.agent` | TypeScript | Runs coding tasks delegated to Claude and returns results to the server. |
| `ALICE_Memory` | PostgreSQL · pgvector | Stores messages, conversation summaries, saved memories, and embeddings. |

The client sends a message to the server. The server gathers the relevant context and asks the model for a response. If ALICE requests a tool, the server runs it and returns the result to the model before sending the answer back to the chat.

## Design inspiration

The project began with an idea from *Vision Quest*: what would it feel like to talk to an assistant who could turn to another intelligence for a different perspective? ALICE gives that idea a practical form. Claude can challenge a technical choice, Dewey gives organization a voice of its own, and ALICE keeps the conversation moving.
