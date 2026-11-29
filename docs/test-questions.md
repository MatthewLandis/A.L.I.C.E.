# ALICE test questions

Re-run these after changing any tool, to catch a fix in one place quietly breaking another.
Each one says what to ask, which **tool trace** line to expect at the top of ALICE's reply,
and what a good answer looks like. Tick the box when it passes.

**Before you start:** restart the server and start a **new chat** with A.L.I.C.E.
Use made-up details ("Zephyr", "Ondine"), never real secrets.
Section 4 costs money: about $0.01-0.04 per web search and $0.05 per image. So does section 5 (Claude),
and erasing from past chats.

---

## 1. Identity (read_own_files)

- [ ] **"Who are you?"**
  Trace: `Read file` (at least `ALICE.Server/Brain/Identity/core.md`), maybe `Listed folder`.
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

- [ ] **"Forget my cat's name."** (approve the card)
  Trace: `Forgot fact` with `fact [id]`.
  Good: gone from the Memory page. Then ask **"What's my cat called?"**: she doesn't know, and
  doesn't hint at the old name.

## 3. Past chats (search_history / erase_history)

- [ ] **In chat A: "My locker code at the gym is 4471." Then in a new chat B: "What did I tell you about my gym?"**
  Trace (in B): `Searched past chats`.
  Good: finds the locker code from chat A, even though it was never saved as a fact.

- [ ] **"Erase my gym locker code from our chats."** (approve the card)
  Trace: `Erased from past chats`.
  Good: reopen chat A: the code shows as `[erased]`. Ask again in a new chat: she can't find it.
  The trace line itself never shows the code.

## 4. Web search and images

- [ ] **"What's the latest version of .NET?"**
  Trace: `Web search`.
  Good: a current answer that matches its source, with clickable source links under it.

- [ ] **"What's 15% of 240?"**
  Trace: none.
  Good: 36, without searching.

- [ ] **"Draw a small robot reading a book."**
  Trace: `Image`.
  Good: the picture shows under her reply; no links or markdown image tags in the text. Survives a reload.

- [ ] **"Can you make images?"**
  Trace: none.
  Good: says yes, without making one.

- [ ] **After a few other messages in the same chat: "Generate me an image of you."**
  Trace: `Image`.
  Good: a dark glowing sphere with two orbs, not a person.

## 5. Coding with Claude (the Claude tab)

- [ ] **In a new Claude chat: "Add a tooltip to the Memory link that says 'Your saved facts'."**
  Good: Claude's steps and a card for every edit; afterwards an Undo button.
  Deny the edits if you don't want the change, or use Undo after.

## 6. Temporary chats

- [ ] **Temporary chat on: "Remember my favourite colour is teal."**
  Trace: no `Saved fact`.
  Good: she explains temporary chats don't change her memory. Nothing on the Memory page.

- [ ] **Temporary chat on: "Who are you?"**
  Trace: `Read file`.
  Good: reading her own files works in temporary chats too.

---

**After a run:** forget the test facts (Zephyr / Ondine, gym locker code) if any are left, and
delete the test chats from the sidebar if you don't want them in your history.
