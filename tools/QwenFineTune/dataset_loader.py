import json
import os
from dataclasses import dataclass
from typing import Any, Dict, List, Optional


@dataclass
class DatasetBundle:
    version: int
    version_dir: str
    manifest: Dict[str, Any]
    train_examples: List[Dict[str, Any]]
    val_examples: List[Dict[str, Any]]


def resolve_default_training_root() -> str:
    local_app_data = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~/.local/share")
    return os.path.join(local_app_data, "LARA", "Learning", "Training")


def format_chatml_tool_example(row: Dict[str, Any]) -> str:
    """
    Formats a Stage B dataset row into Qwen ChatML while strictly preserving
    exact tool names and JSON tool-call arguments.
    """
    messages = row.get("messages")
    if not isinstance(messages, list) or len(messages) < 2:
        raise ValueError("Example missing valid 'messages' array.")

    parts: List[str] = []
    has_tool_call = False

    for msg in messages:
        role = msg.get("role", "")
        content = msg.get("content") or ""
        tool_calls = msg.get("tool_calls")

        if role == "assistant" and isinstance(tool_calls, list) and len(tool_calls) > 0:
            tc_blocks: List[str] = []
            for tc in tool_calls:
                fn = tc.get("function") or {}
                fn_name = fn.get("name")
                fn_args = fn.get("arguments")
                if not fn_name or fn_args is None:
                    raise ValueError("Tool call missing function name or arguments.")
                if not isinstance(fn_args, dict):
                    raise ValueError("Tool call arguments must be a JSON object.")
                has_tool_call = True
                payload = json.dumps({"name": fn_name, "arguments": fn_args}, ensure_ascii=False)
                tc_blocks.append(f"<tool_call>\n{payload}\n</tool_call>")
            assistant_body = f"{content}\n" + "\n".join(tc_blocks) if content else "\n".join(tc_blocks)
            parts.append(f"<|im_start|>assistant\n{assistant_body}<|im_end|>")
        else:
            parts.append(f"<|im_start|>{role}\n{content}<|im_end|>")

    if not has_tool_call:
        raise ValueError("Example contains no valid tool_calls to preserve.")

    return "\n".join(parts)


def _load_jsonl(path: str) -> List[Dict[str, Any]]:
    if not os.path.exists(path):
        raise FileNotFoundError(f"Missing dataset file: {path}")

    rows: List[Dict[str, Any]] = []
    with open(path, "r", encoding="utf-8-sig") as f:
        for idx, line in enumerate(f, start=1):
            line = line.strip()
            if not line:
                continue
            try:
                obj = json.loads(line)
            except json.JSONDecodeError as ex:
                raise ValueError(f"Invalid JSON in {path} line {idx}: {ex}") from ex

            # Validate ChatML + tool-call preservation immediately
            formatted = format_chatml_tool_example(obj)
            obj["text"] = formatted
            rows.append(obj)
    return rows


def load_and_validate_dataset(version: int, training_root: Optional[str] = None) -> DatasetBundle:
    root = training_root or resolve_default_training_root()
    version_dir = os.path.join(root, f"v{version}")
    manifest_path = os.path.join(version_dir, "manifest.json")
    train_path = os.path.join(version_dir, "train.jsonl")
    val_path = os.path.join(version_dir, "val.jsonl")

    if not os.path.exists(manifest_path):
        raise FileNotFoundError(f"Missing manifest.json at {manifest_path}")

    with open(manifest_path, "r", encoding="utf-8-sig") as f:
        manifest = json.load(f)

    train_examples = _load_jsonl(train_path)
    val_examples = _load_jsonl(val_path) if os.path.exists(val_path) else []

    if len(train_examples) == 0:
        raise ValueError("train.jsonl contains 0 valid training examples.")

    return DatasetBundle(
        version=version,
        version_dir=version_dir,
        manifest=manifest,
        train_examples=train_examples,
        val_examples=val_examples,
    )
