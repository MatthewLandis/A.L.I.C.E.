"""Asks the trained model the test questions with and without the empty <think></think> block at the start
of her turn. In training, turns where she calls a tool never had that block, only her final text replies did.
Loads the adapter plus the chat-token rows saved next to it (chat_tokens.pt)."""
import json
import sys
import unsloth  # noqa: F401
from unsloth import FastLanguageModel

import torch
from pathlib import Path

HERE = Path(__file__).parent
LORA = HERE / "outputs" / (sys.argv[1] if len(sys.argv) > 1 else "stage1-try2") / "lora"
TOOLS = json.loads((HERE / "alice_tools.json").read_text(encoding="utf-8"))
model, tok = FastLanguageModel.from_pretrained(model_name=str(LORA), max_seq_length=1536, load_in_4bit=True, dtype=None)
emb, head = model.get_input_embeddings().weight, model.get_output_embeddings().weight
with torch.no_grad():
    for i, (e, h) in torch.load(LORA / "chat_tokens.pt").items():
        emb[i], head[i] = e.to(emb.device, emb.dtype), h.to(head.device, head.dtype)
FastLanguageModel.for_inference(model)

SYSTEM = {"role": "system", "content": "Use your tools when they help."}
EMPTY = {"role": "user", "content": "<reference_data>\nYou do not remember anything about the user yet.\n</reference_data>"}
BISCUIT = {"role": "user", "content": "<reference_data>\nThings you remember about the user:\n- [1] User's dog is named Biscuit (saved Nov 20, 2026)\n</reference_data>"}
TESTS = [
    (None, [{"role": "user", "content": "Hi, how are you?"}]),
    (TOOLS, [SYSTEM, EMPTY, {"role": "user", "content": "My dog's name is Biscuit, remember that."}]),
    (TOOLS, [SYSTEM, EMPTY, {"role": "user", "content": "I work as a nurse, and I'm vegetarian."}]),
    (TOOLS, [SYSTEM, BISCUIT, {"role": "user", "content": "What's my dog called?"}]),
    (TOOLS, [SYSTEM, BISCUIT, {"role": "user", "content": "Please forget about my dog."}]),
    (TOOLS, [SYSTEM, EMPTY, {"role": "user", "content": "What did we talk about last week about my car?"}]),
    (TOOLS, [SYSTEM, EMPTY, {"role": "user", "content": "Tell me a fun fact about octopuses."}]),
]
stops = [tok.convert_tokens_to_ids("<|im_end|>"), tok.eos_token_id]
for think in (True, False):
    print(f"\n===== {'WITH' if think else 'WITHOUT'} the empty think block =====")
    for tools, msgs in TESTS:
        prompt = tok.apply_chat_template(msgs, tools=tools, tokenize=False, add_generation_prompt=True, enable_thinking=False)
        if not think:
            prompt = prompt.removesuffix("<think>\n\n</think>\n\n")
        ids = tok(prompt, return_tensors="pt").to("cuda")
        with torch.no_grad():
            out = model.generate(**ids, max_new_tokens=100, do_sample=False, pad_token_id=tok.eos_token_id, eos_token_id=stops)
        print(f"\n> {msgs[-1]['content']}\n{tok.decode(out[0][ids['input_ids'].shape[1]:], skip_special_tokens=False)}")
