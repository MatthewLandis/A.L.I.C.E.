# ALICE's brain

ALICE's model never changes. What changes is what she reads before every reply: who she is,
what she remembers, and what she has noticed. This folder holds the parts of that which are files.

| Part | Like a brain's | Where | Who writes it |
|---|---|---|---|
| Core | Temperament, conscience | `Brain/core.md` | You only. Fixed facts and values she can't edit. |
| Self | Personality, sense of identity | `Brain/self.md` | ALICE (seeded by you). Every version is kept in the `SelfVersions` table. |
| Facts | Long-term memory | `Memories` table | ALICE, during chats (save/update/forget memory). |
| Conversations | Episodic memory | `Messages` table | Automatic. Searchable by meaning. |
| Chat summary | Short-term memory | `Conversations.Summary` | Automatic, when a chat gets long. |
| Journal | Sleep: sorting the day | `JournalEntries` table | ALICE, after each day (Brain/Journal/DailyJournal.cs). |
| Disagreements | Learning from arguments | `Disagreements` table | ALICE, with each journal entry: who she disagreed with, both positions, and how it ended. |
| Second opinion | Inner critic | Claude (consult_claude) | Claude, when she asks. |

## The disagreement tracker

Every journal entry also lists that day's real disagreements, with you or with Claude (her journal sees
Claude's second opinions), and how each one ended:

| Outcome | Means | Lesson |
|---|---|---|
| `fact_corrected` | She was missing information and got corrected | Check facts first; not a reason to change opinions |
| `she_changed_mind` | A real argument changed her mind | Healthy |
| `she_gave_in` | She dropped her view just because she was pushed | The yes-man habit to avoid |
| `they_changed_mind` | You (or Claude) came round to her view | She was right |
| `still_disagree` | You understood each other and still disagree | She keeps her view |
| `she_ignored` | She never really answered the objection | Engage with objections |

Weekly reflection will look for patterns in these (`GET /api/journal/disagreements?days=7`), so one bad
day can't rewrite who she is, but a habit can.

## The code in this folder

| Folder | What it does |
|---|---|
| `Identity/` | Builds her instructions from core.md + self.md (`AliceInstructions.cs`), and changes self.md while keeping every version (`SelfModel.cs`). |
| `Memory/` | Her facts: the memory tools she calls, saving/updating/forgetting/erasing (`MemoryService.cs`), merging duplicates, and how facts, journal and summary are handed to her (`ReferenceData.cs`). |
| `History/` | Past conversations: search by words and by meaning (`HistoryService.cs`, `EmbeddingService.cs`), and folding long chats into a summary (`ContextWindow.cs`, `SummaryPrompt.cs`). |
| `Journal/` | The daily journal and the background job that writes it (`DailyJournal.cs`, `JournalPrompt.cs`). |

The database tables themselves (`Memory`, `JournalEntry`, `SelfVersion`...) stay in `Data/` with the
others, and the AI calls stay in `Services/OpenAIService.cs`.

## What she reads before each reply

1. `core.md`, then `self.md`, then the rules for her tools (her instructions).
2. Reference data: her saved facts, her newest journal entry, and the summary of this chat.
3. The recent messages of this chat.

## How she changes

- **Daily:** after a day ends she writes a journal entry: what happened, what she noticed about you,
  an honest look at how she did, and questions she has.
- **Weekly (coming next):** she reads the week's journal entries and rewrites `self.md`, with a reason
  for each change. Old versions stay in `SelfVersions`, so any change can be rolled back
  (`POST /api/self/rollback/{id}`).
- `core.md` never changes on its own. It's what keeps her honest while the rest of her evolves.

You can still edit either file by hand: changes apply on her next message, no restart needed.
A hand edit to `self.md` is saved as a new version the next time the server starts, or before she
changes `self.md` herself, so your edit is never lost.
