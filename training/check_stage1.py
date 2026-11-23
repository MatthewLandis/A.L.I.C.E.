"""Checks data/out/stage1.jsonl renders in Qwen3's chat format and fits the training length.
Prints one example of each source so you can read what the model will learn from.
Run: uv run python check_stage1.py
"""
import json
from collections import Counter
from pathlib import Path

from transformers import AutoTokenizer

HERE = Path(__file__).parent
MAX_TOKENS = 4096

tok = AutoTokenizer.from_pretrained(HERE / "models" / "Qwen3-8B-Base")
rows = [json.loads(line) for line in (HERE / "data" / "out" / "stage1.jsonl").read_text(encoding="utf-8").splitlines()]

lengths, too_long, shown = [], Counter(), set()
for row in rows:
    text = tok.apply_chat_template(row["messages"], tools=row.get("tools"), tokenize=False)
    n = len(tok(text)["input_ids"])
    lengths.append(n)
    if n > MAX_TOKENS:
        too_long[row["source"]] += 1
    if row["source"] not in shown and "tool_calls" in json.dumps(row) or row["source"] in ("oasst2", "dolly") and row["source"] not in shown:
        shown.add(row["source"])
        print(f"===== {row['source']} ({n} tokens)\n{text[-1500:]}\n")

lengths.sort()
print(f"{len(rows)} examples; tokens: median {lengths[len(lengths) // 2]}, "
      f"95% under {lengths[int(len(lengths) * 0.95)]}, max {lengths[-1]}")
print(f"over {MAX_TOKENS} tokens (will be dropped in training): {dict(too_long) or 'none'}")
