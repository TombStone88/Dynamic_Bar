import argparse
import json
import os
import subprocess
import sys
from typing import Any, Dict


def build_modelfile_content(gguf_filename: str) -> str:
    return (
        f"FROM ./{gguf_filename}\n"
        "PARAMETER temperature 0.2\n"
        "PARAMETER num_ctx 16384\n"
        'TEMPLATE """{{ if .System }}<|im_start|>system\n{{ .System }}<|im_end|>\n{{ end }}'
        '{{ if .Prompt }}<|im_start|>user\n{{ .Prompt }}<|im_end|>\n{{ end }}'
        '<|im_start|>assistant\n{{ .Response }}<|im_end|>"""\n'
    )


def prepare_ollama_export(
    version: int,
    output_root: str | None = None,
    quantization: str = "q4_k_m",
    dry_run: bool = True,
    register: bool = False,
) -> Dict[str, Any]:
    root = output_root or os.path.join(os.path.dirname(os.path.abspath(__file__)), "output")
    version_dir = os.path.join(root, f"v{version}")
    os.makedirs(version_dir, exist_ok=True)

    candidate_tag = f"lara-qwen:v{version}"
    gguf_filename = f"lara-qwen-v{version}-{quantization.upper()}.gguf"
    gguf_path = os.path.join(version_dir, gguf_filename)
    modelfile_path = os.path.join(version_dir, "Modelfile")

    modelfile_text = build_modelfile_content(gguf_filename)
    with open(modelfile_path, "w", encoding="utf-8") as f:
        f.write(modelfile_text)

    export_info = {
        "version": version,
        "candidate_tag": candidate_tag,
        "export_route": "merge_lora_to_gguf_then_ollama_create",
        "quantization": quantization,
        "gguf_path": gguf_path,
        "modelfile_path": modelfile_path,
        "ollama_create_cmd": ["ollama", "create", candidate_tag, "-f", modelfile_path],
        "dry_run": dry_run,
        "registered": False,
        "production_model_untouched": "qwen3.5:4b",
    }

    with open(os.path.join(version_dir, "export_config.json"), "w", encoding="utf-8") as f:
        json.dump(export_info, f, indent=2)

    if dry_run or not register:
        return export_info

    if not os.path.exists(gguf_path):
        raise FileNotFoundError(f"Merged GGUF not found at {gguf_path}. Run Unsloth GGUF export first.")

    subprocess.check_call(export_info["ollama_create_cmd"])
    export_info["registered"] = True
    return export_info


def main() -> int:
    parser = argparse.ArgumentParser(description="Export LARA Qwen3.5-4B LoRA adapter to GGUF & Ollama candidate tag")
    parser.add_argument("--version", type=int, required=True)
    parser.add_argument("--quantization", default="q4_k_m")
    parser.add_argument("--dry-run", action="store_true", default=False)
    parser.add_argument("--register", action="store_true", default=False)
    args = parser.parse_args()

    res = prepare_ollama_export(
        version=args.version,
        quantization=args.quantization,
        dry_run=args.dry_run or not args.register,
        register=args.register,
    )
    print(json.dumps(res, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
