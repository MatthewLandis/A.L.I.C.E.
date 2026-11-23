"""Stage 1: teach Qwen3-8B-Base to chat and use ALICE's tools (QLoRA with Unsloth).

Run:      uv run python train_stage1.py            (full run)
          uv run python train_stage1.py --smoke    (a few steps, to check everything works)
          uv run python train_stage1.py --resume   (continue from the last checkpoint after Ctrl+C)
Watch:    uv run tensorboard --logdir outputs/stage1-try2/runs   ->  http://localhost:6006
          outputs/stage1-try2/samples.md                          (her answers to the test questions over time)
          outputs/stage1-try2/progress.log                        (one line per log step)
Result:   outputs/stage1-try2/lora   (the trained adapter; exported to GGUF for Ollama in a later step)
"""
import argparse
import gc
import json
import time
from pathlib import Path

import unsloth  # noqa: F401  must be imported before transformers/trl so its speed-ups apply
from unsloth import FastLanguageModel
from unsloth.chat_templates import train_on_responses_only

import torch
from datasets import Dataset
from torch.utils.tensorboard import SummaryWriter
from transformers import TrainerCallback
from trl import SFTConfig, SFTTrainer

HERE = Path(__file__).parent
MODEL = HERE / "models" / "Qwen3-8B-Base"
DATA = HERE / "data" / "out" / "stage1.jsonl"
OUT = HERE / "outputs" / "stage1-try2"   # try 1 (outputs/stage1) had the chat-token flaw
TOOLS = json.loads((HERE / "alice_tools.json").read_text(encoding="utf-8"))
# 95% of the conversations are under ~1,400 tokens. A shorter limit keeps training inside the 12 GB:
# on Windows, running past the GPU's memory doesn't crash, it silently spills into system RAM and
# becomes ~20x slower.
# Measured: the model takes ~6.2 GB and a 2,048-token conversation needs 4+ GB more (scoring every word
# against Qwen's 152k-word vocabulary), which doesn't fit beside other apps in 12 GB. 1,536 does.
MAX_TOKENS = 1536

# The same questions every time, so you can read how her answers change during training.
TEST_PROMPTS = [
    ("chat", None, [{"role": "user", "content": "Hi, how are you?"}]),
    ("instruction", None, [{"role": "user", "content": "How do I reverse a list in C#?"}]),
    ("follow-up", None, [{"role": "user", "content": "Give me one tip for sleeping better."},
                         {"role": "assistant", "content": "Keep the same wake-up time every day, weekends included."},
                         {"role": "user", "content": "Why does that help?"}]),
    ("tool: save", TOOLS, [{"role": "system", "content": "Use your tools when they help."},
                           {"role": "user", "content": "<reference_data>\nYou do not remember anything about the user yet.\n</reference_data>"},
                           {"role": "user", "content": "My dog's name is Biscuit, remember that."}]),
    ("tool: none", TOOLS, [{"role": "system", "content": "Use your tools when they help."},
                           {"role": "user", "content": "<reference_data>\nThings you remember about the user:\n- [1] User's dog is named Biscuit (saved Nov 20, 2026)\n</reference_data>"},
                           {"role": "user", "content": "What's my dog called?"}]),
]


# Qwen's *base* model never used its chat tokens during its own training, so it shipped with all of them
# set to one identical, tiny placeholder row. LoRA can't change those rows, so in the first run she knew
# *when* to end her turn or call a tool but couldn't say it: "end of turn" and "start a tool call" looked the
# same and never won (she rambled on forever and wrote "I'll remember that" instead of calling save_memory).
# Fix: before training, give each one a real, distinct starting row. "End of turn" copies <|endoftext|>,
# which the base model already uses to say "I'm done". The others start from words that describe them.
# These rows aren't part of the LoRA adapter, so they're saved next to it (chat_tokens.pt) for the export.
CHAT_TOKENS = {
    "<|im_start|>": "start of a message",
    "<|im_end|>": None,                      # copies <|endoftext|>
    "<tool_call>": "tool call",
    "</tool_call>": "end of tool call",
    "<tool_response>": "tool result",
    "</tool_response>": "end of tool result",
    "<think>": "think",
    "</think>": "end of thinking",
}


def fix_chat_tokens(model, tokenizer):
    emb = model.get_input_embeddings().weight
    head = model.get_output_embeddings().weight
    normal_emb = emb[:151643].float().norm(dim=1).mean()
    normal_head = head[:151643].float().norm(dim=1).mean()
    eot = tokenizer.convert_tokens_to_ids("<|endoftext|>")
    rows = {}
    with torch.no_grad():
        for token, words in CHAT_TOKENS.items():
            i = tokenizer.convert_tokens_to_ids(token)
            if words is None:
                e, h = emb[eot].clone(), head[eot].clone()
            else:
                pieces = tokenizer.encode(" " + words, add_special_tokens=False)
                e, h = emb[pieces].float().mean(0), head[pieces].float().mean(0)
                e, h = e * normal_emb / e.norm(), h * normal_head / h.norm()   # an average comes out too small
            emb[i], head[i] = e.to(emb.dtype), h.to(head.dtype)
            rows[i] = (emb[i].cpu().clone(), head[i].cpu().clone())
    return rows


class Samples(TrainerCallback):
    """Every `every` steps: answer the test questions and save them to samples.md and TensorBoard."""

    def __init__(self, model, tokenizer, every):
        self.model, self.tokenizer, self.every = model, tokenizer, every
        self.writer = SummaryWriter(str(OUT / "runs" / "samples"))
        self.file = OUT / "samples.md"

    def generate(self, step):
        FastLanguageModel.for_inference(self.model)   # Unsloth's own switch (plain .eval() isn't enough)
        lines = [f"\n## Step {step}  ({time.strftime('%H:%M')})\n"]
        for name, tools, messages in TEST_PROMPTS:
            prompt = self.tokenizer.apply_chat_template(messages, tools=tools, tokenize=False,
                                                        add_generation_prompt=True, enable_thinking=False)
            # Start her turn with nothing, like ALICE will: in training only her final text replies began with
            # an empty <think></think>, so pre-filling it tells her "reply in text" and she never calls a tool.
            prompt = prompt.removesuffix("<think>\n\n</think>\n\n")
            ids = self.tokenizer(prompt, return_tensors="pt").to("cuda")
            with torch.no_grad():
                out = self.model.generate(**ids, max_new_tokens=120, do_sample=False,
                                          pad_token_id=self.tokenizer.eos_token_id,
                                          cache_implementation="dynamic")   # grows as needed, no big preallocated cache
            answer = self.tokenizer.decode(out[0][ids["input_ids"].shape[1]:], skip_special_tokens=False)
            del out, ids
            answer = answer.replace("<think>\n\n</think>\n\n", "").split("<|im_end|>")[0].strip()
            lines.append(f"**{name}:** {messages[-1]['content']}\n\n```\n{answer}\n```\n")
            self.writer.add_text(name, f"**step {step}**\n\n" + answer.replace("\n", "  \n"), step)
        self.writer.flush()
        with self.file.open("a", encoding="utf-8") as f:
            f.write("\n".join(lines))
        # Back to training mode the Unsloth way: this also turns gradient checkpointing back on, which
        # plain .train() doesn't (without it, training needs ~3 GB more and runs out of memory).
        FastLanguageModel.for_training(self.model)
        gc.collect()
        torch.cuda.empty_cache()
        torch.cuda.reset_peak_memory_stats()

    def on_train_begin(self, args, state, control, **kw):
        if state.global_step == 0:
            self.generate(0)   # the base model before any training: it can't hold a conversation yet

    def on_step_end(self, args, state, control, **kw):
        if state.global_step % self.every == 0:
            self.generate(state.global_step)

    def on_train_end(self, args, state, control, **kw):
        self.generate(state.global_step)


class ProgressLog(TrainerCallback):
    """One plain line per log step in progress.log (easy to read from anywhere)."""

    def on_log(self, args, state, control, logs=None, **kw):
        line = {"step": state.global_step, "of": state.max_steps, "time": time.strftime("%H:%M:%S"),
                "gpu_gb": round(torch.cuda.max_memory_allocated() / 2**30, 2), **(logs or {})}
        with (OUT / "progress.log").open("a", encoding="utf-8") as f:
            f.write(json.dumps(line) + "\n")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--smoke", action="store_true", help="run 6 steps to check the setup")
    parser.add_argument("--resume", action="store_true", help="continue from the last checkpoint")
    parser.add_argument("--no-samples", action="store_true", help="skip the test questions (memory diagnosis)")
    parser.add_argument("--probe", type=int, default=0, metavar="STEPS",
                        help="a short real run (e.g. 60 steps) to check she's learning, then stop")
    args = parser.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)

    # A hard limit just under the real GPU memory (other apps use ~1 GB). Without it, Windows quietly lends
    # the GPU system RAM when it's full, PyTorch never sees "out of memory", never reuses its cache, and
    # training slows to a crawl. With it, PyTorch frees and reuses its cached memory instead.
    torch.cuda.set_per_process_memory_fraction(0.85)

    model, tokenizer = FastLanguageModel.from_pretrained(
        model_name=str(MODEL), max_seq_length=MAX_TOKENS, load_in_4bit=True, dtype=None)
    chat_token_rows = fix_chat_tokens(model, tokenizer)
    model = FastLanguageModel.get_peft_model(
        model, r=32, lora_alpha=32, lora_dropout=0,
        target_modules=["q_proj", "k_proj", "v_proj", "o_proj", "gate_proj", "up_proj", "down_proj"],
        use_gradient_checkpointing="unsloth", random_state=42)

    # Each conversation rendered in Qwen3's chat format (the same format Ollama uses), too-long ones dropped.
    rows = [json.loads(line) for line in DATA.read_text(encoding="utf-8").splitlines()]
    texts, dropped = [], {}
    for r in rows:
        t = tokenizer.apply_chat_template(r["messages"], tools=r.get("tools"), tokenize=False)
        if len(tokenizer(t)["input_ids"]) <= MAX_TOKENS:
            texts.append(t)
        else:
            dropped[r["source"]] = dropped.get(r["source"], 0) + 1
    print(f"Dropped as longer than {MAX_TOKENS} tokens: {dropped or 'none'}")
    split = Dataset.from_dict({"text": texts}).train_test_split(test_size=0.02, seed=42)
    if args.smoke:
        split["test"] = split["test"].select(range(10))   # a quick check, not a full evaluation
    print(f"Training on {len(split['train'])} conversations, checking on {len(split['test'])} it never trains on.")

    config = SFTConfig(
        output_dir=str(OUT / "checkpoints"),
        dataset_text_field="text",
        max_length=MAX_TOKENS,
        per_device_train_batch_size=1,
        gradient_accumulation_steps=16,         # still 16 conversations per step, one at a time
        num_train_epochs=2,
        max_steps=6 if args.smoke else (args.probe or -1),
        learning_rate=2e-4,
        lr_scheduler_type="cosine",
        warmup_steps=30,
        optim="adamw_8bit",
        weight_decay=0.01,
        bf16=True,
        logging_steps=1 if args.smoke else 5,
        eval_strategy="steps",
        eval_steps=3 if args.smoke else 100,
        per_device_eval_batch_size=1,
        save_strategy="no" if args.smoke or args.probe else "steps",
        save_steps=200,
        save_total_limit=3,
        report_to="tensorboard",
        logging_dir=str(OUT / "runs" / ("smoke" if args.smoke else "train")),
        dataset_num_proc=1,                     # Windows: no multiprocessing for data prep
        dataloader_num_workers=0,
        seed=42,
    )
    trainer = SFTTrainer(model=model, tokenizer=tokenizer, args=config,
                         train_dataset=split["train"], eval_dataset=split["test"])
    # Learn only from the assistant's turns (her replies and tool calls), not from the user's messages
    # or tool results, which arrive as user turns in Qwen3's format.
    trainer = train_on_responses_only(trainer, instruction_part="<|im_start|>user\n",
                                      response_part="<|im_start|>assistant\n")
    if not args.no_samples:
        trainer.add_callback(Samples(model, tokenizer, every=3 if args.smoke else 200))
    trainer.add_callback(ProgressLog())

    free, total = torch.cuda.mem_get_info()
    print(f"GPU memory before training: {(total - free) / 2**30:.1f} of {total / 2**30:.1f} GB used")
    trainer.train(resume_from_checkpoint=args.resume or None)
    print(f"Peak GPU memory: {torch.cuda.max_memory_reserved() / 2**30:.1f} GB")

    if not (args.smoke or args.probe):
        model.save_pretrained(str(OUT / "lora"))
        tokenizer.save_pretrained(str(OUT / "lora"))
        torch.save(chat_token_rows, OUT / "lora" / "chat_tokens.pt")
        print(f"Done. Adapter saved to {OUT / 'lora'}")


if __name__ == "__main__":
    main()
