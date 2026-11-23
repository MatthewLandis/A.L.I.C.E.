"""Loads the model the way training does and reports whether it really is 4-bit, and how much GPU memory it takes."""
import unsloth  # noqa: F401
from unsloth import FastLanguageModel

import torch
from pathlib import Path

model, tok = FastLanguageModel.from_pretrained(
    model_name=str(Path(__file__).parent / "models" / "Qwen3-8B-Base"), max_seq_length=2048, load_in_4bit=True, dtype=None)
kinds = {}
for name, module in model.named_modules():
    kinds[type(module).__name__] = kinds.get(type(module).__name__, 0) + 1
print("4-bit layers:", {k: v for k, v in kinds.items() if "4bit" in k.lower() or "Linear" in k})
print("is_loaded_in_4bit:", getattr(model, "is_loaded_in_4bit", None))
print("quantization_config:", getattr(model.config, "quantization_config", None))
print(f"GPU memory after load: {torch.cuda.memory_allocated() / 2**30:.2f} GB allocated")
