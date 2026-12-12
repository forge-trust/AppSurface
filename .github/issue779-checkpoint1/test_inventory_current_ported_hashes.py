"""The fixed None inventory pins are checked without native dispatch."""

import importlib.util
import json
from pathlib import Path
import time
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("c1_inventory_hash_driver", ROOT / "run-native.py")
driver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(driver)


class CurrentPortedInventoryTests(unittest.TestCase):
    def test_production_inventory_loader_checks_every_ported_current_file(self):
        raw, inventory = driver.inventory_raw(time.monotonic() + 10)

        self.assertEqual(raw, (ROOT / "procedures/inventory.json").read_bytes())
        ported = [row for row in inventory["files"] if row.get("ported_path") is not None]
        self.assertGreater(len(ported), 0)
        # inventory_raw is the source-owned check used by prepare and run; it
        # rejects stale digests, aliases, and duplicate port paths before the
        # fixed baseline can dispatch native work.
        paths = [row["ported_path"] for row in ported]
        self.assertEqual(len(paths), len(set(paths)))
        staging_path = "procedures/staging.py"
        self.assertIn(staging_path, paths)

    def test_stale_port_pin_is_rejected_before_any_dispatch(self):
        original_read = driver.binding.read
        inventory_path = ROOT / "procedures/inventory.json"
        inventory = json.loads(inventory_path.read_bytes())
        template_path = "procedures/slot/checkpoint-none.sh.in"
        row = next(item for item in inventory["files"]
                   if item.get("ported_path") == template_path)
        live_digest = driver.binding.digest((ROOT / template_path).read_bytes())
        row["ported_sha256"] = ("0" if live_digest[0] != "0" else "1") + live_digest[1:]

        def read(path, *args, **kwargs):
            if Path(path) == inventory_path:
                return json.dumps(inventory, separators=(",", ":")).encode()
            return original_read(path, *args, **kwargs)

        with patch.object(driver.binding, "read", side_effect=read):
            with self.assertRaises(driver.binding.Rejected) as rejected:
                driver.inventory_raw(time.monotonic() + 10)
        self.assertEqual(str(rejected.exception), "procedure-file-binding")

    def test_slot_and_family_adapters_load_through_the_dispatcher(self):
        deadline = time.monotonic() + 10
        _, inventory = driver.inventory_raw(deadline)
        for selector in ("None",):
            with self.subTest(selector=selector):
                adapter = driver.adapter(selector, inventory, deadline=deadline)
                expected = ROOT / "procedures" / driver.ADAPTERS[selector]
                self.assertEqual(str(expected), adapter.execute.__code__.co_filename)
                self.assertEqual(str(expected), adapter.verify_retained_evidence.__code__.co_filename)


if __name__ == "__main__":
    unittest.main()
