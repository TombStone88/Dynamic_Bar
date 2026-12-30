import json
import os
import shutil
import tempfile
import unittest

from dataset_loader import format_chatml_tool_example, load_and_validate_dataset
from export_ollama import prepare_ollama_export
from train_qlora import load_and_validate_config, run_pipeline
from vram_guard import VramStatus, check_hardware_safety


class StageCPipelineTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.mkdtemp(prefix="lara_stage_c_")
        self.train_root = os.path.join(self.temp_dir, "Training")
        self.v1_dir = os.path.join(self.train_root, "v1")
        self.out_root = os.path.join(self.temp_dir, "output")
        os.makedirs(self.v1_dir, exist_ok=True)

        manifest = {"DatasetVersion": 1, "TrainCount": 1, "ValidationCount": 1}
        with open(os.path.join(self.v1_dir, "manifest.json"), "w", encoding="utf-8") as f:
            json.dump(manifest, f)

        sample_row = {
            "example_id": "ex1",
            "source_record_id": "rec1",
            "messages": [
                {"role": "user", "content": "scroll down"},
                {
                    "role": "assistant",
                    "content": "",
                    "tool_calls": [{"function": {"name": "scroll_screen", "arguments": {"direction": "down"}}}],
                },
            ],
        }
        with open(os.path.join(self.v1_dir, "train.jsonl"), "w", encoding="utf-8") as f:
            f.write(json.dumps(sample_row) + "\n")
        with open(os.path.join(self.v1_dir, "val.jsonl"), "w", encoding="utf-8") as f:
            f.write(json.dumps(sample_row) + "\n")

        self.config_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.json")

    def tearDown(self):
        shutil.rmtree(self.temp_dir, ignore_errors=True)

    def test_dataset_loading_and_chatml_tool_preservation(self):
        bundle = load_and_validate_dataset(1, training_root=self.train_root)
        self.assertEqual(len(bundle.train_examples), 1)
        self.assertEqual(len(bundle.val_examples), 1)
        text = bundle.train_examples[0]["text"]
        self.assertIn("<|im_start|>user\nscroll down<|im_end|>", text)
        self.assertIn("<tool_call>", text)
        self.assertIn('"name": "scroll_screen"', text)
        self.assertIn('"direction": "down"', text)

    def test_config_validation_and_vram_guard(self):
        cfg = load_and_validate_config(self.config_path)
        self.assertEqual(cfg["base_model"], "Qwen/Qwen3.5-4B")

        low_vram = VramStatus(True, "RTX 3050 6GB", 6144, 1815, ["qwen3.5:4b"])
        safety = check_hardware_safety(cfg, status=low_vram)
        self.assertFalse(safety["safe_to_train"])
        self.assertGreaterEqual(len(safety["warnings"]), 2)

        ok_vram = VramStatus(True, "RTX 3050 6GB", 6144, 5600, [])
        safety_ok = check_hardware_safety(cfg, status=ok_vram)
        self.assertTrue(safety_ok["safe_to_train"])

    def test_dry_run_and_ollama_export_without_production_promotion(self):
        meta = run_pipeline(
            version=1,
            config_path=self.config_path,
            dry_run=True,
            training_root=self.train_root,
            output_root=self.out_root,
        )
        self.assertTrue(meta["dry_run"])
        self.assertTrue(os.path.exists(os.path.join(self.out_root, "v1", "training_config.json")))
        self.assertTrue(os.path.exists(os.path.join(self.out_root, "v1", "run_metadata.json")))

        exp = prepare_ollama_export(version=1, output_root=self.out_root, dry_run=True, register=False)
        self.assertEqual(exp["candidate_tag"], "lara-qwen:v1")
        self.assertEqual(exp["production_model_untouched"], "qwen3.5:4b")
        self.assertFalse(exp["registered"])
        self.assertTrue(os.path.exists(exp["modelfile_path"]))


if __name__ == "__main__":
    unittest.main(verbosity=2)
