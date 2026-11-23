"""Chats with alice:stage1 through Ollama's API, the way ALICE's server will: her tools, no system prompt
beyond the tool rule, memory as <reference_data>. Prints what she says or which tool she calls.

    .venv\\Scripts\\python.exe ollama\\test_ollama.py
"""
import json
import urllib.request
from pathlib import Path

TOOLS = json.loads((Path(__file__).parent.parent / "alice_tools.json").read_text(encoding="utf-8"))
SYSTEM = {"role": "system", "content": "Use your tools when they help."}
EMPTY = {"role": "user", "content": "<reference_data>\nYou do not remember anything about the user yet.\n</reference_data>"}
BISCUIT = {"role": "user", "content": "<reference_data>\nThings you remember about the user:\n- [1] User's dog is named Biscuit (saved Nov 20, 2026)\n</reference_data>"}
TESTS = [
    (False, [{"role": "user", "content": "Hi, how are you?"}]),
    (False, [{"role": "user", "content": "How do I reverse a list in C#?"}]),
    (True, [SYSTEM, EMPTY, {"role": "user", "content": "My dog's name is Biscuit, remember that."}]),
    (True, [SYSTEM, BISCUIT, {"role": "user", "content": "What's my dog called?"}]),
    (True, [SYSTEM, BISCUIT, {"role": "user", "content": "Please forget about my dog."}]),
    (True, [SYSTEM, EMPTY, {"role": "user", "content": "What did we talk about last week about my car?"}]),
    (True, [SYSTEM, EMPTY, {"role": "user", "content": "Tell me a fun fact about octopuses."}]),
    # A full round trip: she calls the tool, gets the result, then answers.
    (True, [SYSTEM, EMPTY, {"role": "user", "content": "My dog's name is Biscuit, remember that."},
            {"role": "assistant", "content": "", "tool_calls": [{"function": {"name": "save_memory", "arguments": {"fact": "User's dog is named Biscuit"}}}]},
            {"role": "tool", "content": "Saved."}]),
]

for use_tools, messages in TESTS:
    body = {"model": "alice:stage1", "messages": messages, "stream": False, "options": {"temperature": 0}}
    if use_tools:
        body["tools"] = TOOLS
    req = urllib.request.Request("http://127.0.0.1:11434/api/chat", data=json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    msg = json.loads(urllib.request.urlopen(req, timeout=300).read())["message"]
    last = next(m["content"] for m in reversed(messages) if m["role"] in ("user", "tool"))
    print(f"\n> {last}")
    for call in msg.get("tool_calls") or []:
        print(f"  [tool call] {call['function']['name']} {json.dumps(call['function']['arguments'])}")
    if msg.get("content"):
        print("  " + msg["content"].strip().replace("\n", "\n  ")[:600])
