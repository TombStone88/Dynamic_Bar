import subprocess
from dataclasses import dataclass
from typing import Any, Dict, List, Optional


@dataclass
class VramStatus:
    gpu_available: bool
    gpu_name: str
    total_vram_mb: int
    free_vram_mb: int
    ollama_loaded_models: List[str]


def detect_vram_status() -> VramStatus:
    gpu_name = "None"
    total_mb = 0
    free_mb = 0
    gpu_available = False

    try:
        out = subprocess.check_output(
            ["nvidia-smi", "--query-gpu=name,memory.total,memory.free", "--format=csv,noheader,nounits"],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5,
        ).strip()
        if out:
            first = out.splitlines()[0].split(",")
            if len(first) >= 3:
                gpu_name = first[0].strip()
                total_mb = int(float(first[1].strip()))
                free_mb = int(float(first[2].strip()))
                gpu_available = True
    except Exception:
        pass

    ollama_models: List[str] = []
    try:
        ps_out = subprocess.check_output(
            ["ollama", "ps"],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5,
        ).strip()
        lines = [ln.strip() for ln in ps_out.splitlines() if ln.strip()]
        if len(lines) > 1:
            for ln in lines[1:]:
                ollama_models.append(ln.split()[0])
    except Exception:
        pass

    return VramStatus(
        gpu_available=gpu_available,
        gpu_name=gpu_name,
        total_vram_mb=total_mb,
        free_vram_mb=free_mb,
        ollama_loaded_models=ollama_models,
    )


def estimate_qlora_memory_mb(config: Dict[str, Any]) -> Dict[str, int]:
    """
    Conservative memory estimate for Qwen3.5-4B 4-bit NF4 QLoRA on consumer GPUs.
    Includes base 4-bit weights (~2.5 GB), LoRA adapters + paged 8-bit optimizer,
    and activation memory scaled by max_seq_length and batch_size.
    """
    seq_len = int(config.get("max_seq_length", 1024))
    batch_size = int(config.get("per_device_train_batch_size", 1))
    lora_r = int(config.get("lora_r", 8))
    grad_ckpt = bool(config.get("gradient_checkpointing", True))

    base_weights_mb = 2600 if config.get("load_in_4bit", True) else 8200
    lora_and_opt_mb = 350 + (lora_r * 16)
    act_per_1k = 900 if grad_ckpt else 2400
    activations_mb = int((seq_len / 1024.0) * batch_size * act_per_1k)
    cuda_overhead_mb = 550

    estimated_vram_mb = base_weights_mb + lora_and_opt_mb + activations_mb + cuda_overhead_mb
    estimated_ram_mb = 8500  # Tokenizer, dataset, PyTorch, and CPU merge/offload headroom
    return {
        "estimated_vram_mb": estimated_vram_mb,
        "estimated_ram_mb": estimated_ram_mb,
    }


def check_hardware_safety(config: Dict[str, Any], status: Optional[VramStatus] = None) -> Dict[str, Any]:
    st = status or detect_vram_status()
    est = estimate_qlora_memory_mb(config)
    min_required = max(int(config.get("min_free_vram_mb", 4800)), est["estimated_vram_mb"])

    warnings: List[str] = []
    if st.ollama_loaded_models:
        warnings.append(f"Ollama has loaded model(s) in VRAM: {', '.join(st.ollama_loaded_models)}. Unload before training.")
    if not st.gpu_available:
        warnings.append("No NVIDIA GPU detected via nvidia-smi.")
    elif st.free_vram_mb < min_required:
        warnings.append(
            f"Free VRAM ({st.free_vram_mb} MB) is below required ({min_required} MB). "
            "Stop Ollama/GPU apps before starting actual training."
        )

    return {
        "gpu_available": st.gpu_available,
        "gpu_name": st.gpu_name,
        "total_vram_mb": st.total_vram_mb,
        "free_vram_mb": st.free_vram_mb,
        "ollama_loaded_models": st.ollama_loaded_models,
        "estimated_vram_mb": est["estimated_vram_mb"],
        "estimated_ram_mb": est["estimated_ram_mb"],
        "min_required_vram_mb": min_required,
        "safe_to_train": len(warnings) == 0,
        "warnings": warnings,
    }
