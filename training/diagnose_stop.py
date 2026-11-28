"""Why doesn't she stop, and why doesn't she call tools?

Qwen's *base* model never saw the chat-format tokens (<|im_end|>, <tool_call>, ...) during its own training,
so their rows in the model's output layer are tiny. LoRA can't change those rows, so even when she "wants"
to end her turn or call a tool, those tokens can't win. This script prints the row sizes, then scales the
weak rows up to normal size (in memory only) and re-asks the test questions, to see if that's the whole story.
"""
import json
import unsloth  # noqa: F401
from unsloth import FastLanguageModel

import torch
from pathlib import Path

HERE = Path(__file__).parent
TOOLS = json.loads((HERE / "alice_tools.json").read_text(encoding="utf-8"))
model, tok = FastLanguageModel.from_pretrained(
    model_name=str(HERE / "outputs" / "stage1" / "lora"), max_seq_length=1536, load_in_4bit=True, dtype=None)
FastLanguageModel.for_inference(model)

emb = model.get_input_embeddings().weight
head = model.get_output_embeddings().weight
avg_emb = emb[:151643].float().norm(dim=1).mean()
avg_head = head[:151643].float().norm(dim=1).mean()
print(f"average row size: input {avg_emb:.3f}, output {avg_head:.3f}")
special = ["<|im_end|>", "<|im_start|>", "<|endoftext|>", "<tool_call>", "</tool_call>",
           "<tool_response>", "</tool_response>", "<think>", "</think>"]
weak = []
for t in special:
    i = tok.convert_tokens_to_ids(t)
    e, h = emb[i].float().norm(), head[i].float().norm()
    print(f"{t:18} id={i}  input {e:.3f}  output {h:.3f}")
    if h < 0.5 * avg_head:
        weak.append(i)

TESTS = [
    (None, [{"role": "user", "content": "Hi, how are you?"}]),
    (None, [{"role": "user", "content": "Give me one tip for sleeping better."},
            {"role": "assistant", "content": "Keep the same wake-up time every day, weekends included."},
            {"role": "user", "content": "Why does that help?"}]),
    (TOOLS, [{"role": "system", "content": "Use your tools when they help."},
             {"role": "user", "content": "<reference_data>\nYou do not remember anything about the user yet.\n</reference_data>"},
             {"role": "user", "content": "My dog's name is Biscuit, remember that."}]),
    (TOOLS, [{"role": "system", "content": "Use your tools when they help."},
             {"role": "user", "content": "<reference_data>\nThings you remember about the user:\n- [1] User's dog is named Biscuit (saved Nov 20, 2026)\n</reference_data>"},
             {"role": "user", "content": "What's my dog called?"}]),
]


def ask(label):
    print(f"\n===== {label} =====")
    for tools, msgs in TESTS:
        prompt = tok.apply_chat_template(msgs, tools=tools, tokenize=False, add_generation_prompt=True, enable_thinking=False)
        ids = tok(prompt, return_tensors="pt").to("cuda")
        with torch.no_grad():
            out = model.generate(**ids, max_new_tokens=150, do_sample=False, pad_token_id=tok.eos_token_id,
                                 eos_token_id=[tok.convert_tokens_to_ids("<|im_end|>"), tok.eos_token_id])
        text = tok.decode(out[0][ids["input_ids"].shape[1]:], skip_special_tokens=False)
        print(f"\n> {msgs[-1]['content']}\n{text.replace('<think>\n\n</think>\n\n', '')}")


ask("as trained")
with torch.no_grad():
    for i in weak:
        head[i] *= avg_head / head[i].float().norm()
ask(f"with the {len(weak)} weak output rows scaled to normal size")
