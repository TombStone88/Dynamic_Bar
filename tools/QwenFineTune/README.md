# LARA Phase 8, Stage C — Offline Qwen3.5-4B Fine-Tuning & Ollama Export

## 1. Model Compatibility Investigation
- **Selected Checkpoint:** `Qwen/Qwen3.5-4B` (over `Qwen/Qwen3.5-4B-Base`).
  - **Architecture:** `model_type: "qwen3_5"`, `Qwen3_5ForConditionalGeneration` — natively multimodal with a 3:1 hybrid attention stack (`linear_attention` / Gated DeltaNet + `full_attention`), `hidden_size: 2560`, `intermediate_size: 9216`.
  - **Why `Qwen/Qwen3.5-4B`:** Already instruction- and ChatML/tool-call-aligned, matching LARA's production `qwen3.5:4b` Ollama model. `Qwen3.5-4B-Base` lacks chat/tool alignment and would risk losing tool-calling syntax on small personal datasets.
- **Framework Requirements:** Because `qwen3_5` uses hybrid Gated DeltaNet layers, older `transformers` / `peft` / `llama.cpp` releases do not support it. Use `transformers >= 4.57.0`, `peft >= 0.14.0`, `trl >= 0.12.0`, `bitsandbytes >= 0.45.0`, `accelerate >= 1.1.0`, and `unsloth` (latest git) for QLoRA + GGUF export.

## 2. Windows 11 vs. WSL2 Setup
- **Dry-run, dataset validation, VRAM checks, and Modelfile generation** run natively on Windows 11 Python 3.10+.
- **Actual QLoRA GPU training & GGUF export** require **WSL2 (Ubuntu 22.04/24.04, Python 3.11/3.12, CUDA 12.x)** because `triton` and `unsloth` kernels are Linux-first and Windows Python 3.14 lacks prebuilt CUDA/bitsandbytes wheels.

### WSL2 Setup Commands
```bash
python3 -m venv .venv_qwen
source .venv_qwen/bin/activate
pip install -r requirements.txt
```

## 3. Hardware Safety (RTX 3050 6 GB VRAM / 16 GB RAM)
- Always stop/unload Ollama models before training (`ollama stop qwen3.5:4b`) so >= 4.8 GB VRAM is free.
- Keep `max_seq_length <= 1024`, `per_device_train_batch_size = 1`, `gradient_accumulation_steps = 8`, `gradient_checkpointing = true`, and text-only tool-call examples (no vision/images during QLoRA).

## 4. Usage
```bash
# 1. Dry-run validation (safe, zero downloads, zero training)
python train_qlora.py --version 1 --dry-run

# 2. Dry-run Ollama export & Modelfile generation
python export_ollama.py --version 1 --dry-run
```
