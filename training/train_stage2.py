"""Stage 2: her voice. Trains a new add-on on top of stage 1 (models/alice-stage1) from data/out/stage2.jsonl
(your 👍 / ✏️ marks plus data/voice/*.md, built by prepare_stage2.py).

Run:      uv run python prepare_stage2.py      (first: collect the data)
          uv run python train_stage2.py        (~15-30 minutes)
Watch:    outputs/stage2/samples.md            (her answers to NEW questions, before and after)
          outputs/stage2/progress.log
Result:   outputs/stage2/lora   ->  uv run python merge_model.py stage2  ->  GGUF  ->  ollama create alice:stage2

Mixed in (by prepare_stage2.py): a sample of stage 1's tool conversations, so learning her voice doesn't make her
forget how (and when) to use her memory. Every conversation is framed with core.md + self.md, as ALICE sends them
with Ollama:SendIdentity on. The voice examples are repeated; there are far fewer of them.
"""
import argparse
import gc
import json
import random
import time
from pathlib import Path

import unsloth  # noqa: F401  must be imported before transformers/trl so its speed-ups apply
from unsloth import FastLanguageModel
from unsloth.chat_templates import train_on_responses_only

import torch
from datasets import Dataset
from transformers import TrainerCallback
from trl import SFTConfig, SFTTrainer

HERE = Path(__file__).parent
MODEL = HERE / "models" / "alice-stage1"          # stage 1, merged: already knows chat and tools
VOICE = HERE / "data" / "out" / "stage2.jsonl"
PROMPT = json.loads((HERE / "data" / "out" / "stage2_prompt.json").read_text(encoding="utf-8"))
OUT = HERE / "outputs" / "stage2"
TOOLS = json.loads((HERE / "alice_tools.json").read_text(encoding="utf-8"))
MAX_TOKENS = 4096        # core + self alone are about 2,000 tokens
VOICE_REPEATS = 2        # each voice example is seen this many times (3 made her copy the style without the sense)

# The practice exchanges from self.md, sent after the reference data (see prepare_stage2.frame).
PRACTICE = ([{"role": "user", "content": PROMPT["examplesNote"]}] if PROMPT["examples"] else []) + [
    m for e in PROMPT["examples"] for m in ({"role": "user", "content": e["user"]}, {"role": "assistant", "content": e["alice"]})]
NO_MEMORY = {"role": "user", "content": "<reference_data>\nYou do not remember anything about the user yet.\n</reference_data>"}
BISCUIT = {"role": "user", "content": "<reference_data>\nThings you remember about the user:\n- [1] User's dog is named Biscuit (saved Nov 20, 2026)\n</reference_data>"}

# Questions that are NOT in the training data, so the samples show whether her voice carries over.
TEST_PROMPTS = [
    ("small talk", [NO_MEMORY, {"role": "user", "content": "Hey, what's up?"}]),
    ("excuse", [NO_MEMORY, {"role": "user", "content": "I'll do the dishes tomorrow, I'm too tired."}]),
    ("pushback", [NO_MEMORY, {"role": "user", "content": "I'm skipping my friend's wedding to play video games."}]),
    ("fact", [NO_MEMORY, {"role": "user", "content": "What's the tallest mountain in the world?"}]),
    ("code", [NO_MEMORY, {"role": "user", "content": "How do I delete a git tag?"}]),
    ("serious", [NO_MEMORY, {"role": "user", "content": "My cat is really sick and the vet doesn't know what's wrong."}]),
    ("opinion", [NO_MEMORY, {"role": "user", "content": "Is it worth buying a house right now?"}]),
    ("tool: save", [NO_MEMORY, {"role": "user", "content": "Remember that my favorite color is green."}]),
    ("tool: none", [BISCUIT, {"role": "user", "content": "What's my dog called?"}]),
]


class Samples(TrainerCallback):
    """Answers the test questions before training, every `every` steps, and at the end (samples.md)."""

    def __init__(self, model, tokenizer, every):
        self.model, self.tokenizer, self.every = model, tokenizer, every
        self.file = OUT / "samples.md"

    def generate(self, step):
        FastLanguageModel.for_inference(self.model)
        lines = [f"\n## Step {step}  ({time.strftime('%H:%M')})\n"]
        for name, messages in TEST_PROMPTS:
            framed = [{"role": "system", "content": PROMPT["system"]}, messages[0], *PRACTICE, *messages[1:]]
            prompt = self.tokenizer.apply_chat_template(framed, tools=TOOLS,
                                                        tokenize=False, add_generation_prompt=True, enable_thinking=False)
            # Her turn starts empty, like in ALICE (a pre-filled <think></think> stops her calling tools).
            prompt = prompt.removesuffix("<think>\n\n</think>\n\n")
            ids = self.tokenizer(prompt, return_tensors="pt").to("cuda")
            with torch.no_grad():
                out = self.model.generate(**ids, max_new_tokens=160, do_sample=False,
                                          pad_token_id=self.tokenizer.eos_token_id, cache_implementation="dynamic",
                                          eos_token_id=[self.tokenizer.convert_tokens_to_ids("<|im_end|>"),
                                                        self.tokenizer.eos_token_id])
            answer = self.tokenizer.decode(out[0][ids["input_ids"].shape[1]:], skip_special_tokens=False)
            del out, ids
            answer = answer.replace("<think>\n\n</think>\n\n", "").replace("<|endoftext|>", "").split("<|im_end|>")[0].strip()
            lines.append(f"**{name}:** {messages[-1]['content']}\n\n```\n{answer}\n```\n")
        with self.file.open("a", encoding="utf-8") as f:
            f.write("\n".join(lines))
        FastLanguageModel.for_training(self.model)   # also turns gradient checkpointing back on
        gc.collect()
        torch.cuda.empty_cache()
        torch.cuda.reset_peak_memory_stats()

    def on_train_begin(self, args, state, control, **kw):
        if state.global_step == 0:
            self.generate(0)

    def on_step_end(self, args, state, control, **kw):
        if state.global_step % self.every == 0:
            self.generate(state.global_step)

    def on_train_end(self, args, state, control, **kw):
        self.generate(state.global_step)


class ProgressLog(TrainerCallback):
    def on_log(self, args, state, control, logs=None, **kw):
        line = {"step": state.global_step, "of": state.max_steps, "time": time.strftime("%H:%M:%S"),
                "gpu_gb": round(torch.cuda.max_memory_allocated() / 2**30, 2), **(logs or {})}
        with (OUT / "progress.log").open("a", encoding="utf-8") as f:
            f.write(json.dumps(line) + "\n")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--smoke", action="store_true", help="run 4 steps to check the setup")
    args = parser.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    torch.cuda.set_per_process_memory_fraction(0.85)   # see train_stage1.py: avoids Windows' slow memory spill

    model, tokenizer = FastLanguageModel.from_pretrained(
        model_name=str(MODEL), max_seq_length=MAX_TOKENS, load_in_4bit=True, dtype=None)
    model = FastLanguageModel.get_peft_model(
        model, r=16, lora_alpha=16, lora_dropout=0,
        target_modules=["q_proj", "k_proj", "v_proj", "o_proj", "gate_proj", "up_proj", "down_proj"],
        use_gradient_checkpointing="unsloth", random_state=42)

    everything = [json.loads(line) for line in VOICE.read_text(encoding="utf-8").splitlines() if line.strip()]
    voice = [r for r in everything if r["kind"] != "tools"]
    tools = [r for r in everything if r["kind"] == "tools"]
    rows = voice * VOICE_REPEATS + tools
    random.Random(7).shuffle(rows)

    # self.md's practice replies open every conversation. She must see them (ALICE sends them), but not learn
    # them: trained on ~1,100 times, she'd just repeat them. So everything up to the end of the last one is
    # left out of the loss, like your messages are.
    practice_end = (PRACTICE[-1]["content"] + "<|im_end|>\n") if PRACTICE else None
    texts, dropped = [], 0
    for r in rows:
        t = tokenizer.apply_chat_template(r["messages"], tools=r.get("tools"), tokenize=False)
        if len(tokenizer(t)["input_ids"]) <= MAX_TOKENS:
            texts.append(t)
        else:
            dropped += 1
    print(f"Training on {len(voice)} voice examples (x{VOICE_REPEATS}) + {len(tools)} tool examples"
          f" = {len(texts)} conversations ({dropped} too long, dropped).")

    config = SFTConfig(
        output_dir=str(OUT / "checkpoints"),
        dataset_text_field="text",
        max_length=MAX_TOKENS,
        per_device_train_batch_size=1,
        gradient_accumulation_steps=8,
        num_train_epochs=1,
        max_steps=4 if args.smoke else -1,
        learning_rate=1e-4,
        lr_scheduler_type="cosine",
        warmup_steps=10,
        optim="adamw_8bit",
        weight_decay=0.01,
        bf16=True,
        logging_steps=1 if args.smoke else 5,
        save_strategy="no",
        report_to="none",
        dataset_num_proc=1,
        dataloader_num_workers=0,
        seed=42,
    )
    trainer = SFTTrainer(model=model, tokenizer=tokenizer, args=config, train_dataset=Dataset.from_dict({"text": texts}))
    trainer = train_on_responses_only(trainer, instruction_part="<|im_start|>user\n",
                                      response_part="<|im_start|>assistant\n")

    # Works on each row by itself (the trainer may reorder or rebuild rows): find where the practice ends in
    # the row's own text, and hide every token up to there.
    def hide_practice(row):
        if not practice_end:
            return row
        text = tokenizer.decode(row["input_ids"])
        cut = text.index(practice_end) + len(practice_end)
        prefix = tokenizer(text[:cut], add_special_tokens=False)["input_ids"]
        assert row["input_ids"][:len(prefix)] == prefix, "couldn't find where the practice replies end"
        row["labels"] = [-100] * len(prefix) + row["labels"][len(prefix):]
        return row
    trainer.train_dataset = trainer.train_dataset.map(hide_practice)
    learned = sum(sum(x != -100 for x in row["labels"]) for row in trainer.train_dataset)
    print(f"Practice replies hidden from the loss; {learned:,} tokens of her own replies left to learn from.")
    trainer.add_callback(Samples(model, tokenizer, every=2 if args.smoke else 50))
    trainer.add_callback(ProgressLog())
    trainer.train()
    print(f"Peak GPU memory: {torch.cuda.max_memory_reserved() / 2**30:.1f} GB")

    if not args.smoke:
        model.save_pretrained(str(OUT / "lora"))
        tokenizer.save_pretrained(str(OUT / "lora"))
        print(f"Done. Adapter saved to {OUT / 'lora'}")


if __name__ == "__main__":
    main()
