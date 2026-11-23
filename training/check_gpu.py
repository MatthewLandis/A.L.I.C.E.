"""Quick check that the training setup can use the GPU. Run: uv run python check_gpu.py"""
import sys
import time

import torch

print(f"Python {sys.version.split()[0]}, PyTorch {torch.__version__}, CUDA build {torch.version.cuda}")
if not torch.cuda.is_available():
    sys.exit("FAIL: PyTorch can't see a CUDA GPU.")

props = torch.cuda.get_device_properties(0)
free, total = torch.cuda.mem_get_info()
print(f"GPU: {props.name}, compute {props.major}.{props.minor}, "
      f"{total / 2**30:.1f} GB total, {free / 2**30:.1f} GB free")

# A real calculation on the GPU, in bfloat16 (what training uses).
a = torch.randn(8192, 8192, device="cuda", dtype=torch.bfloat16)
b = torch.randn(8192, 8192, device="cuda", dtype=torch.bfloat16)
for _ in range(3):   # warm-up: the first calls pick kernels and are slow, so don't time them
    a @ b
torch.cuda.synchronize()
start = time.perf_counter()
for _ in range(20):
    c = a @ b
torch.cuda.synchronize()
seconds = time.perf_counter() - start
print(f"Matrix test: {20 * 2 * 8192**3 / seconds / 1e12:.0f} TFLOPS (bf16)")

# The training libraries load (Unsloth patches the GPU kernels on import, which uses Triton).
import bitsandbytes  # noqa: E402,F401  4-bit loading (QLoRA)
import unsloth  # noqa: E402,F401
print(f"Unsloth {unsloth.__version__} loaded.")
print("OK: ready to train.")
