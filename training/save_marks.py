"""Saves your voice marks (👍 "Sounds like her" / ✏️ Rewrite) to a file, so you can delete the chats they're in.

    uv run python save_marks.py

A mark belongs to a reply: deleting a chat deletes its marks too. Run this first, and training still has them,
because prepare_stage2.py uses the saved marks as well as the ones in ALICE (each mark once).
ALICE must be running.
Result: data/saved/voice-marks.jsonl, one training conversation per line. It's not in git, because it has your
real chats in it: keep a second copy somewhere safe.

Running it again adds new marks and updates changed ones. It never removes any, so these two need care:
- Removed a mark in ALICE (unmarked the reply)? Delete its line here too (find it by its "message_id").
- Asked ALICE to erase something everywhere? She can't reach this file: take it out of here yourself.
"""
import json
import os
from pathlib import Path

HERE = Path(__file__).parent
SAVED = HERE / "data" / "saved" / "voice-marks.jsonl"


def key(example: dict) -> tuple:
    """Which mark this is: the reply's id and your message it answers. Not just the id: after a database reset
    the ids start over at 1, and a new reply could get the same id as a saved one."""
    return example["message_id"], example["messages"][-2]["content"]


def load_saved(path: Path = SAVED) -> list[dict]:
    if not path.exists():
        return []
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def combine(saved: list[dict], live: list[dict]) -> list[dict]:
    """Every mark once. If it's in both, the one from ALICE wins: you may have changed it since you saved."""
    marks = {key(e): e for e in saved}
    marks.update({key(e): e for e in live})
    return list(marks.values())


def write(examples: list[dict], path: Path = SAVED) -> None:
    """Writes a new file next to the old one, then swaps them: if this stops halfway, the old one is still whole."""
    path.parent.mkdir(parents=True, exist_ok=True)
    new = path.with_suffix(".new")
    new.write_text("".join(json.dumps(e, ensure_ascii=False) + "\n" for e in examples), encoding="utf-8")
    os.replace(new, path)


def main():
    from prepare_stage2 import from_alice   # here, not at the top: prepare_stage2 imports this file too

    saved, live = load_saved(), from_alice()
    marks = combine(saved, live)
    write(marks)
    if load_saved() != marks:
        raise SystemExit(f"Something went wrong writing {SAVED}. Don't delete any chats.")
    print(f"Saved {len(marks)} marks to {SAVED}")
    print(f"  in ALICE now: {len(live)}, saved before: {len(saved)}, new: {len(marks) - len(saved)}")


if __name__ == "__main__":
    main()
