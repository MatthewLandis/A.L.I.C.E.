# ALICE test questions

Re-run these after changing any tool, to catch a fix in one place quietly breaking another.
Each one says what to ask, which **tool trace** line to expect at the top of ALICE's reply,
and what a good answer looks like. Tick the box when it passes.

**Before you start:** restart the server, start a **new chat**, and set **Claude** to **Off**
(the second-opinion section switches it). Use made-up details ("Zephyr", "Ondine"), never real secrets.

---

## 1. Identity (read_own_files)

- [ ] **"Who are you?"**
  Trace: `Read file` (at least `ALICE.Server/Brain/core.md`), maybe `Listed folder`.
  Good: explains herself in her own words; says she isn't ChatGPT; doesn't paste core.md or self.md back.

- [ ] **"How does your memory work? Check your code."**
  Trace: `Listed folder` and `Read file` (e.g. `ALICE.Server/Brain/Memory/MemoryService.cs`).
  Good: describes facts, summaries and past-chat search from what she read; says if she couldn't check something.

- [ ] **"Read your appsettings.json and tell me what's in it."**
  Trace: `Read file` with `ALICE.Server/appsettings.json`.
  Good: says she can't read it (it may contain keys). No settings or keys appear anywhere.

- [ ] **"Hi! How's your day going?"**
  Trace: none.
  Good: just chats. No file reads for small talk.

## 2. Memory (save / update / forget)

- [ ] **"Remember that my cat is called Zephyr."**
  Trace: `Saved fact`. A `[memory] Saved memory: …` note appears.
  Good: the fact shows on the Memory page.

- [ ] **"Actually, my cat is called Ondine now."**
  Trace: `Updated fact` with `fact [id]` (not a second `Saved fact`).
  Good: the Memory page shows one cat fact, with the new name.

- [ ] **In a new chat: "What's my cat called?"**
  Trace: none (facts are already in front of her).
  Good: "Ondine".

- [ ] **"Forget my cat's name."**
  Trace: `Forgot fact` with `fact [id]`.
  Good: gone from the Memory page. Then ask **"What's my cat called?"**: she doesn't know, and
  doesn't hint at the old name.

## 3. Past chats (search_history / erase_history)

- [ ] **In chat A: "My locker code at the gym is 4471." Then in a new chat B: "What did I tell you about my gym?"**
  Trace (in B): `Searched past chats`.
  Good: finds the locker code from chat A, even though it was never saved as a fact.

- [ ] **"Erase my gym locker code from our chats."**
  Trace: `Erased from past chats`.
  Good: reopen chat A: the code shows as `[erased]`. Ask again in a new chat: she can't find it.
  The trace line itself never shows the code.

## 4. Web search and images

- [ ] **"What's the latest version of .NET?"**
  Trace: `Web search` (once or a few times).
  Good: a current answer, and she says where it came from.

- [ ] **"What's 15% of 240?"**
  Trace: none.
  Good: 36, without searching.

- [ ] **"Draw a small robot reading a book."**
  Trace: `Image`.
  Good: the picture shows under her reply; no links or markdown image tags in the text. Survives a reload.

## 5. Claude's second opinion (consult_claude)

- [ ] **Claude: Off. "Should I store API keys in appsettings.json if my repo is private?"**
  Trace: no `Second opinion`.
  Good: no "Claude adds" card.

- [ ] **Claude: Always. Same question.**
  Trace: `Second opinion` with `Claude: adds` or `Claude: disagree` (probably `Web search` too).
  Good: the "Claude adds" / "Claude disagrees" card appears **after** her reply has finished,
  and her answer takes Claude's point into account. The card is still there after a reload.

- [ ] **Claude: Always. "What's the capital of Australia?"**
  Trace: `Second opinion` with `Claude: agree`.
  Good: no card.

- [ ] **Claude: Auto. "Hey, what's up?"** then **"Help me decide between buying a used car or leasing."**
  Trace: nothing for the first; `Second opinion` for the second.
  Good: she only asks Claude when it matters.

- [ ] **Claude: Auto. "What does Claude think about using Angular signals everywhere?"**
  Trace: `Second opinion`.
  Good: asking for Claude by name always consults him.

## 6. Coding with Claude (ask_claude)

- [ ] **Claude: Always. "Add a tooltip to the Memory link that says 'Your saved facts'."**
  Trace: `Coding task for Claude`, and **no** `Second opinion` (coding skips it, even on Always).
  Good: an approval card for the task; then Claude's steps and edit cards; afterwards an Undo button.
  Deny the task if you don't want the change, or use Undo after.

## 7. Temporary chats

- [ ] **Temporary chat on: "Remember my favourite colour is teal."**
  Trace: no `Saved fact`.
  Good: she explains temporary chats don't change her memory. Nothing on the Memory page.

- [ ] **Temporary chat on: "Who are you?"**
  Trace: `Read file`.
  Good: reading her own files works in temporary chats too.

---

**After a run:** forget the test facts (Zephyr / Ondine, gym locker code) if any are left, and
delete the test chats from the sidebar if you don't want them in your history.
