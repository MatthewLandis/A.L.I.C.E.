"""Merges the stage 1 add-on into a full model, ready to convert to GGUF for Ollama.

    uv run python merge_stage1.py [stage1-try2]

Uses the full-precision base model (not the 4-bit one used for training) and runs on the CPU, since 16 GB
of weights don't fit beside anything else on a 12 GB GPU. Takes a few minutes and ~20 GB of RAM.
Result: models/alice-stage1 (a normal Hugging Face model folder).
"""
import sys
from pathlib import Path

import torch
from peft import PeftModel
from transformers import AutoModelForCausalLM, AutoTokenizer

HERE = Path(__file__).parent
BASE = HERE / "models" / "Qwen3-8B-Base"
LORA = HERE / "outputs" / (sys.argv[1] if len(sys.argv) > 1 else "stage1-try2") / "lora"
OUT = HERE / "models" / "alice-stage1"

print("Loading the base model...")
model = AutoModelForCausalLM.from_pretrained(str(BASE), dtype=torch.bfloat16, device_map="cpu")

# The chat-token rows (end of turn, tool call, ...) were fixed before training and aren't in the add-on.
emb, head = model.get_input_embeddings().weight, model.get_output_embeddings().weight
with torch.no_grad():
    for i, (e, h) in torch.load(LORA / "chat_tokens.pt").items():
        emb[i], head[i] = e.to(emb.dtype), h.to(head.dtype)

print("Merging the add-on...")
model = PeftModel.from_pretrained(model, str(LORA)).merge_and_unload()

# Stop at the end of her turn. She ends with <|endoftext|> (her "end of turn" token started as a copy of it),
# so both count as "done".
tok = AutoTokenizer.from_pretrained(str(LORA))
model.generation_config.eos_token_id = [tok.convert_tokens_to_ids("<|im_end|>"), tok.convert_tokens_to_ids("<|endoftext|>")]

print(f"Saving to {OUT}...")
model.save_pretrained(str(OUT), max_shard_size="5GB")
tok.save_pretrained(str(OUT))
print("Done.")
