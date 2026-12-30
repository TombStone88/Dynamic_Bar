import argparse
import json
import os
import sys
from datetime import datetime, timezone
from typing import Any, Dict

from dataset_loader import load_and_validate_dataset
from vram_guard import check_hardware_safety

REQUIRED_CONFIG_KEYS = [
    "base_model",
    "base_model_revision",
    "max_seq_length",
    "load_in_4bit",
    "lora_r",
    "lora_alpha",
    "lora_dropout",
    "target_modules",
    "per_device_train_batch_size",
    "gradient_accumulation_steps",
    "gradient_checkpointing",
    "learning_rate",
    "num_train_epochs",
]


def load_and_validate_config(config_path: str) -> Dict[str, Any]:
    with open(config_path, "r", encoding="utf-8-sig") as f:
        cfg = json.load(f)

    for key in REQUIRED_CONFIG_KEYS:
        if key not in cfg:
            raise ValueError(f"Missing required config key: {key}")

    if int(cfg["per_device_train_batch_size"]) != 1:
        raise ValueError("For 6 GB VRAM safety, per_device_train_batch_size must be 1.")
    if int(cfg["max_seq_length"]) > 2048:
        raise ValueError("max_seq_length > 2048 is unsafe on 6 GB VRAM.")
    if not bool(cfg["gradient_checkpointing"]):
        raise ValueError("gradient_checkpointing must be enabled for 6 GB VRAM.")
    return cfg


def resolve_output_dir(version: int, output_root: str | None = None) -> str:
    root = output_root or os.path.join(os.path.dirname(os.path.abspath(__file__)), "output")
    return os.path.join(root, f"v{version}")


def run_pipeline(
    version: int,
    config_path: str,
    dry_run: bool = True,
    training_root: str | None = None,
    output_root: str | None = None,
) -> Dict[str, Any]:
    cfg = load_and_validate_config(config_path)
    bundle = load_and_validate_dataset(version=version, training_root=training_root)
    hw = check_hardware_safety(cfg)

    out_dir = resolve_output_dir(version, output_root)
    os.makedirs(out_dir, exist_ok=True)
    log_path = os.path.join(out_dir, "training.log")
    run_meta_path = os.path.join(out_dir, "run_metadata.json")
    saved_cfg_path = os.path.join(out_dir, "training_config.json")

    with open(saved_cfg_path, "w", encoding="utf-8") as f:
        json.dump(cfg, f, indent=2)

    metadata = {
        "version": version,
        "dry_run": dry_run,
        "timestamp_utc": datetime.now(timezone.utc).isoformat(),
        "base_model": cfg["base_model"],
        "base_model_revision": cfg["base_model_revision"],
        "dataset_version": bundle.manifest.get("DatasetVersion", version),
        "train_count": len(bundle.train_examples),
        "val_count": len(bundle.val_examples),
        "hardware_check": hw,
        "adapter_dir": os.path.join(out_dir, "adapter"),
    }

    with open(run_meta_path, "w", encoding="utf-8") as f:
        json.dump(metadata, f, indent=2)

    with open(log_path, "a", encoding="utf-8") as lf:
        lf.write(f"[{metadata['timestamp_utc']}] dry_run={dry_run} train={len(bundle.train_examples)} val={len(bundle.val_examples)} safe={hw['safe_to_train']}\n")

    if dry_run:
        return metadata

    if not hw["safe_to_train"]:
        raise RuntimeError("Hardware safety check failed: " + " | ".join(hw["warnings"]))

    # Actual QLoRA execution (requires WSL2 Linux + Unsloth/Transformers + CUDA)
    try:
        import torch
        from datasets import Dataset
        from transformers import TrainingArguments
        from trl import SFTTrainer
        from unsloth import FastLanguageModel
    except ImportError as ex:
        raise RuntimeError(
            f"QLoRA training dependencies not installed in this environment ({ex}). "
            "Run inside WSL2 Ubuntu with requirements.txt installed."
        ) from ex

    adapter_dir = os.path.join(out_dir, "adapter")
    checkpoint_dir = os.path.join(out_dir, "checkpoints")
    os.makedirs(adapter_dir, exist_ok=True)
    os.makedirs(checkpoint_dir, exist_ok=True)

    model, tokenizer = FastLanguageModel.from_pretrained(
        model_name=cfg["base_model"],
        revision=cfg["base_model_revision"],
        max_seq_length=int(cfg["max_seq_length"]),
        dtype=None,
        load_in_4bit=bool(cfg["load_in_4bit"]),
    )

    model = FastLanguageModel.get_peft_model(
        model,
        r=int(cfg["lora_r"]),
        target_modules=cfg["target_modules"],
        lora_alpha=int(cfg["lora_alpha"]),
        lora_dropout=float(cfg["lora_dropout"]),
        bias="none",
        use_gradient_checkpointing="unsloth",
    )

    train_ds = Dataset.from_list([{"text": ex["text"]} for ex in bundle.train_examples])
    val_ds = Dataset.from_list([{"text": ex["text"]} for ex in bundle.val_examples]) if bundle.val_examples else None

    args = TrainingArguments(
        output_dir=checkpoint_dir,
        per_device_train_batch_size=int(cfg["per_device_train_batch_size"]),
        gradient_accumulation_steps=int(cfg["gradient_accumulation_steps"]),
        learning_rate=float(cfg["learning_rate"]),
        num_train_epochs=int(cfg["num_train_epochs"]),
        warmup_ratio=float(cfg.get("warmup_ratio", 0.05)),
        optim=cfg.get("optim", "paged_adamw_8bit"),
        fp16=not torch.cuda.is_bf16_supported(),
        bf16=torch.cuda.is_bf16_supported(),
        logging_steps=1,
        save_strategy="epoch",
        eval_strategy="epoch" if val_ds is not None else "no",
        report_to="none",
    )

    trainer = SFTTrainer(
        model=model,
        tokenizer=tokenizer,
        train_dataset=train_ds,
        eval_dataset=val_ds,
        dataset_text_field="text",
        max_seq_length=int(cfg["max_seq_length"]),
        args=args,
    )

    try:
        train_result = trainer.train()
        metrics = dict(train_result.metrics)
        if val_ds is not None:
            metrics.update(trainer.evaluate())
        model.save_pretrained(adapter_dir)
        tokenizer.save_pretrained(adapter_dir)
        with open(os.path.join(out_dir, "eval_metrics.json"), "w", encoding="utf-8") as mf:
            json.dump(metrics, mf, indent=2)
    except torch.cuda.OutOfMemoryError as oom_ex:
        emergency_dir = os.path.join(checkpoint_dir, "oom_emergency")
        os.makedirs(emergency_dir, exist_ok=True)
        model.save_pretrained(emergency_dir)
        raise RuntimeError(f"CUDA OOM during training; saved emergency adapter to {emergency_dir}") from oom_ex

    return metadata


def main() -> int:
    parser = argparse.ArgumentParser(description="LARA Qwen3.5-4B QLoRA Fine-Tuning Pipeline")
    parser.add_argument("--version", type=int, required=True, help="Dataset version N under Training/v{N}")
    parser.add_argument("--config", default=os.path.join(os.path.dirname(__file__), "config.json"))
    parser.add_argument("--dry-run", action="store_true", default=False, help="Validate without downloading or training")
    parser.add_argument("--execute", action="store_true", default=False, help="Actually run QLoRA training")
    args = parser.parse_args()

    dry_run = not args.execute or args.dry_run
    result = run_pipeline(version=args.version, config_path=args.config, dry_run=dry_run)
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
