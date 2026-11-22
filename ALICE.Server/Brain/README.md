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
| Journal | Sleep: sorting the day | `JournalEntries` table | ALICE, after each day (Services/DailyJournal.cs). |
| Second opinion | Inner critic | Claude (consult_claude) | Claude, when she asks. |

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
