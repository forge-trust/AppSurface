"""Check the source bytes loaded and installed by native adapters without dispatch."""

import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import time
import types
import unittest
from unittest.mock import patch

import binding
from fixture_test_support import MATERIALIZER, ROOT, fixture_inputs, fixture_source


def _adapter(name, rel):
    spec = importlib.util.spec_from_file_location(name, ROOT / "procedures" / rel)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


slot = _adapter("c1_slot_materialization", "slot/bridge.py")
family = _adapter("c1_family_materialization", "n11/bridge.py")
n09 = _adapter("c1_n09_materialization", "n09/adapter.py")
n10 = _adapter("c1_n10_materialization", "n10/adapter.py")
n15 = _adapter("c1_n15_materialization", "n15/adapter.py")
n16 = _adapter("c1_n16_materialization", "n16/adapter.py")
dispatcher_source = _adapter("c1_dispatcher_materialization", "dispatcher_source.py")
retainer_source = _adapter("c1_retainer_materialization", "retainer_source.py")
SOURCE_ROOT = ROOT.parents[1]
SOURCE_PREFIX = ROOT.relative_to(SOURCE_ROOT).as_posix() + "/"

ORIGINAL_DIGESTS = {
    "None": "876baa089443ef246d63929cca6d35ad33f654d30483c307c943b085709ca8b5",
    "N04": "f8c59d167135498cc068623644cdea9496e98fbd8b9a78f92a6e23c03d231138",
    "N05": "d49aef3d880ca12789b9798762152180d794126e8fe307d7e581e3a595bac2b4",
    "N06": "8731ae10d1bca1b7a7230950f56de33d715237fc040584febe2c6e538a082efe",
    "N07": "29e48717f01f790b165f1c23b64b3116e84e33a435b93ba7741aed788b81eb4f",
    "N08": "1079fdddf5cf875d6645eb36260254ecc85289f79cffbbcd94b645d1ba0c3743",
    "N09": "98e59ffd94db97da06ec9cd4f9aaab81f94eeee5435d434a313b66afffcfbddf",
    "N10": "0a8a4acea577ee24fb8a8ffbb454f5dabc14136b990cbfa9c3df77936db9f314",
    "N11": "8d376fe890252a48e96aa22d57f848a4fc4af905c5cbdbc2326e0ec43cb501a8",
    "N12": "8426616955483793a94a4f373204957a0b8ddbe00be8cb11788801d539a0bfd3",
    "N16": "529ddf88cf7330f17fcc2a82b2b29ae6b27a0ea07bd9896326df94ae5af32ffd",
}
ORIGINAL_RETAINER_DIGESTS = {
    "None": "30e643a42b4d0d65fb77d07f34a0efdd811328240d25f4f30b8c0d11714b909f",
    "N04": "096b1f8672839560ded52dd18b0faa19123164b854c55aacec43352618ba6346",
    "N05": "a6427331feee6fb9c065fa4f1e5461d7b5e2a3751bdbeb320840a63ac506fc3e",
    "N06": "a6427331feee6fb9c065fa4f1e5461d7b5e2a3751bdbeb320840a63ac506fc3e",
    "N07": "6d1abb54b5b6f518bda64de754a2b8ff5fdb7dd94124ddaadba75af27a904f01",
    "N08": "f1e1851742b098c92c03adda7588593b9b9efb80198e928dbf68ffa918d3074a",
    "N09": "403703eaef7640dd6c93d33ad540e8a76dcda00670173f88529d335607f1f7ae",
    "N10": "2f4defe92bb4dd97b51435d456b8cbfb10a6c5c90afca8bf782f8a6500144024",
    "N11": "fd0f4bf9160f0d60a60f18b66470b1bb499024b296fbcfa08d50381bada5005c",
    "N12": "30e643a42b4d0d65fb77d07f34a0efdd811328240d25f4f30b8c0d11714b909f",
    "N15": "6ba3f76b69e95eb1084e22f4745da1f28dd93bcf7b7a59ac27fe47b8597d461c",
}
ORIGINAL_DISPATCH_DIGESTS = {
    "slot": "b9c94b96ab6fe54ceeaa425e24e77ed2f270506eed2be222b7fd0dd527e6fade",
    "N09": "d1105a7fc48b21c984f5156a7a134f5c489d705d5da9e25a48400ce9273400fe",
    "N10": "529606af45fa486d0bbc2fd7fcc0de7a28bb34d5e96914e6fb35b48969feff9f",
    "N11": "61642b17a01cfe5f48714ba6476313aed8e51ae261a16635a5a777b02768ebe7",
    "N12": "9909a73fe7bc4ce37cb74273c6c1a23119c1753e52e23030576266c885c14294",
    "N15": "8a44ace4c3b37a68f9c8c41ac94b9f04e6c903670024dc4aa22bf406658eae8f",
    "N16": "42598ea4af8a741361bcd8020897914cb2eefdf6e2e995d7e3d47c86ae7aebe3",
}


class FixtureMaterializationTests(unittest.TestCase):
    def setUp(self):
        inventory = json.loads((ROOT / "procedures/inventory.json").read_bytes())
        self.capture = {"files": {
            SOURCE_PREFIX + row["ported_path"]: {"sha256": row["ported_sha256"]}
            for row in inventory["files"] if row.get("ported_path")
        }}

    def test_bridges_reject_incomplete_or_mismatched_handoff_before_staging(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory).resolve()
            output.chmod(0o700)
            original_lstat = Path.lstat

            def root_owned(path):
                metadata = original_lstat(path)
                if path == output or path.parent == output:
                    return types.SimpleNamespace(
                        st_mode=metadata.st_mode, st_uid=0, st_gid=0, st_nlink=metadata.st_nlink
                    )
                return metadata

            def read_input(path, cap, *, deadline):
                raw = Path(path).read_bytes()
                self.assertLessEqual(len(raw), cap)
                self.assertEqual(deadline, original_deadline)
                return raw

            for bridge, selector, prefix in (
                (slot, "N04", "c1-slot-peer"),
                (family, "N11", "c1-stall-descendant"),
            ):
                source = "a" * 40
                validator = ROOT / "binding.py"
                capture = bridge.canonical({"source": source})
                build = bridge.canonical({
                    "source_root": str(SOURCE_ROOT),
                    "tool": {"root": "/tool"},
                    "runtime": {"root": "/runtime"},
                })
                inventory = b"{}\n"
                context = {
                    "selector": selector, "source": source, "output": str(output),
                    "capture_path": str(output / "source.json"),
                    "capture_sha256": bridge.sha(capture),
                    "build_receipt_path": str(output / "build-receipt.json"),
                    "build_receipt_sha256": bridge.sha(build),
                    "binding_validator": str(validator),
                    "binding_validator_sha256": bridge.sha(validator.read_bytes()),
                    "tool_root": "/tool", "runtime_root": "/runtime",
                    "generation": "b" * 32, "workflow_identity": "github-actions-1-1",
                }
                files = {
                    "source.json": capture, "build-receipt.json": build,
                    "procedure-inventory.json": inventory,
                    "plan.json": bridge.canonical({
                        "source": source, "selector": selector,
                        "source_capture_sha256": context["capture_sha256"],
                        "build_receipt_sha256": context["build_receipt_sha256"],
                        "procedure_inventory_sha256": bridge.sha(inventory),
                    }),
                    "execution.json": bridge.canonical({
                        "generation": "c" * 32, "workflow_identity": context["workflow_identity"],
                    }),
                }
                for name, raw in files.items():
                    path = output / name
                    path.write_bytes(raw)
                    path.chmod(0o600)
                for name, expected in (
                    ("procedure-inventory.json", "dispatcher-output"),
                    (None, "dispatcher-plan"),
                ):
                    with self.subTest(selector=selector, expected=expected):
                        if name:
                            (output / name).unlink()
                        original_deadline = time.monotonic() + 5
                        with (
                            patch.object(bridge, "sys", types.SimpleNamespace(platform="linux")),
                            patch.object(bridge, "os", types.SimpleNamespace(geteuid=lambda: 0, listdir=os.listdir)),
                            patch.object(Path, "lstat", root_owned),
                            patch.object(bridge, "read", side_effect=read_input),
                            patch.object(bridge, "load", return_value=binding) as load,
                            patch.object(binding, "verify_build"),
                        ):
                            with self.assertRaisesRegex(ValueError, f"^{prefix}-{expected}$"):
                                bridge.prerequisites(context, deadline=original_deadline)
                            load.assert_called_once_with(
                                validator, {"source": source}, SOURCE_ROOT, deadline=original_deadline
                            )
                        if name:
                            (output / name).write_bytes(files[name])
                            (output / name).chmod(0o600)

    def materialize(self, case):
        deadline = time.monotonic() + 5
        if case in slot.CASES:
            return slot.checkpoint_source(case, SOURCE_ROOT, self.capture, deadline=deadline)
        if case in family.CASES:
            return family.checkpoint_source(case, SOURCE_ROOT, self.capture, deadline=deadline)
        adapter = {"N09": n09, "N10": n10, "N16": n16}[case]
        return adapter.checkpoint_source(self.capture, deadline=deadline)

    def install_retainer(self, case, directory):
        def save(target, raw):
            with target.open("xb") as stream:
                stream.write(raw)

        deadline = time.monotonic() + 5
        adapters = {"N09": n09, "N10": n10, "N15": n15}
        if case in adapters:
            return adapters[case].install_retainer(self.capture, save, directory, deadline=deadline)
        bridge = slot if case in slot.CASES else family
        return bridge.install_retainer(case, SOURCE_ROOT, self.capture, save, directory, deadline=deadline)

    def dispatch(self, case):
        deadline = time.monotonic() + 5
        if case in slot.CASES:
            return slot.dispatch_source(case, SOURCE_ROOT, self.capture, deadline=deadline)
        if case in family.CASES:
            return family.dispatch_source(case, SOURCE_ROOT, self.capture, deadline=deadline)
        adapter = {"N09": n09, "N10": n10, "N15": n15, "N16": n16}[case]
        return adapter.dispatch_source(self.capture, deadline=deadline)

    def test_all_selectors_match_original_installed_bytes(self):
        self.assertEqual(set(fixture_source.TEMPLATES), set(ORIGINAL_DIGESTS))
        for case, expected in ORIGINAL_DIGESTS.items():
            with self.subTest(case=case):
                self.assertEqual(expected, slot.sha(self.materialize(case)))

    def test_detached_fixture_inputs_are_declared_for_each_selector(self):
        ports = json.loads((ROOT / "procedures/inventory.json").read_bytes())["ports"]
        for case in ORIGINAL_DIGESTS:
            with self.subTest(case=case):
                inputs = fixture_inputs(case)
                self.assertEqual(len(inputs), len(set(inputs)))
                self.assertEqual(set(), set(inputs) - set(ports[case]["procedures"]))

    def test_fragment_tables_reject_missing_and_unexpected_markers(self):
        n04 = (ROOT / fixture_source.TEMPLATES["N04"]).read_bytes()
        n07 = (ROOT / fixture_source.TEMPLATES["N07"]).read_bytes()
        for case, template in (
            ("N04", n04.replace(fixture_source.PREFLIGHT_MARKER, b"")),
            ("N07", n07 + b"\n@ORDINARY_OS_BATCH_FULL_PASS@\n"),
        ):
            with self.subTest(case=case):
                def read_source(rel):
                    return template if rel == fixture_source.TEMPLATES[case] else (ROOT / rel).read_bytes()

                with self.assertRaisesRegex(ValueError, "^checkpoint-template-markers$"):
                    fixture_source.materialize(case, read_source)

    def test_bounded_failure_reporting_keeps_the_original_python_trust_labels(self):
        for case in ("None", "N08", "N10", "N16"):
            with self.subTest(case=case):
                script = self.materialize(case)
                start = script.index(b"report_bounded_failure() {\n")
                end = script.index(b"\n}\n", start) + 3
                program = script[start:end] + (
                    b"diagnostic_failure_reported=0\n"
                    b"diagnostic_stage=python-trust\n"
                    b"report_bounded_failure 124 stat\n"
                )
                result = subprocess.run(["/bin/bash", "--noprofile", "--norc"], input=program,
                                        capture_output=True, timeout=3, check=True)
                label = b"other" if case == "None" else b"python-trust"
                self.assertEqual(b"FIXTURE_BOUNDED_FAILURE:" + label + b":stat:124\n", result.stderr)

    def test_materializer_manifest_template_and_fragments_must_match_capture(self):
        for case in ("N05", "N08", "N12"):
            for rel in fixture_inputs(case):
                with self.subTest(case=case, path=rel), patch.dict(
                    self.capture["files"], {SOURCE_PREFIX + rel: {"sha256": "0" * 64}}
                ):
                    expected = "source-module" if rel == MATERIALIZER else "installed-procedure"
                    with self.assertRaisesRegex(ValueError, expected + "$"):
                        self.materialize(case)

    def test_shared_preflight_is_capture_bound_for_all_six_selectors(self):
        rel = SOURCE_PREFIX + fixture_source.PREFLIGHT
        with patch.dict(self.capture["files"], {rel: {"sha256": "0" * 64}}):
            for case in ("N04", "N08", "N09", "N10", "N11", "N16"):
                with self.subTest(case=case), self.assertRaisesRegex(
                    ValueError, "(procedure-binding|installed-procedure|resource-source)$"
                ):
                    self.materialize(case)

    def test_shared_n03_prerequisite_is_capture_bound_in_both_bridges(self):
        rel = SOURCE_PREFIX + fixture_source.N03_PREREQUISITE
        with patch.dict(self.capture["files"], {rel: {"sha256": "0" * 64}}):
            for case in ("N05", "N11"):
                with self.subTest(case=case), self.assertRaisesRegex(ValueError, "installed-procedure$"):
                    self.materialize(case)

    def test_declarations_inside_shared_preflight_are_capture_bound(self):
        for _, fragment in fixture_source.NEGATIVE_OS_DECLARATION_FRAGMENTS:
            with self.subTest(fragment=fragment), patch.dict(
                self.capture["files"], {SOURCE_PREFIX + fragment: {"sha256": "0" * 64}}
            ):
                with self.assertRaisesRegex(ValueError, "installed-procedure$"):
                    self.materialize("N11")

    def test_normal_exit_fragments_are_capture_bound_in_both_bridges(self):
        for case in ("None", "N12"):
            for _, fragment in fixture_source.NORMAL_EXIT_FRAGMENTS:
                with self.subTest(case=case, fragment=fragment), patch.dict(
                    self.capture["files"], {SOURCE_PREFIX + fragment: {"sha256": "0" * 64}}
                ):
                    with self.assertRaisesRegex(ValueError, "installed-procedure$"):
                        self.materialize(case)

    def test_retainer_installs_the_original_script_bytes_and_mode(self):
        self.assertEqual(set(retainer_source.RETAINERS), set(ORIGINAL_RETAINER_DIGESTS))
        with tempfile.TemporaryDirectory() as parent:
            for case, expected in ORIGINAL_RETAINER_DIGESTS.items():
                with self.subTest(case=case):
                    reviewed = Path(parent) / case
                    reviewed.mkdir(mode=0o700)
                    self.assertEqual(expected, self.install_retainer(case, reviewed))
                    installed = reviewed / "retain-native.sh"
                    self.assertEqual(expected, slot.sha(installed.read_bytes()))
                    self.assertEqual(0o500, installed.stat().st_mode & 0o777)

    def test_retainer_rejects_stale_source_pins_before_installing(self):
        for case in ("None", "N09", "N10", "N12", "N15"):
            template, _ = retainer_source.RETAINERS[case]
            prefix = () if case in ("N10", "N15") else (retainer_source.PREFIX,)
            for rel in (template, *prefix, retainer_source.SETUP, retainer_source.EXIT, retainer_source.SUFFIX):
                with self.subTest(case=case, source=rel), tempfile.TemporaryDirectory() as directory, patch.dict(
                    self.capture["files"], {SOURCE_PREFIX + rel: {"sha256": "0" * 64}}
                ):
                    reviewed = Path(directory)
                    with self.assertRaisesRegex(ValueError, "(installed-procedure|procedure-binding|current-procedure)$"):
                        self.install_retainer(case, reviewed)
                    self.assertEqual([], list(reviewed.iterdir()))

    def test_retainer_rejects_a_capture_bound_prefix_that_changes_the_full_script(self):
        prefix = ROOT / retainer_source.PREFIX
        changed = prefix.read_bytes() + b"# changed prefix\n"
        original = slot.read

        def read(path, *args, **kwargs):
            return changed if path == prefix else original(path, *args, **kwargs)

        self.capture["files"][SOURCE_PREFIX + retainer_source.PREFIX]["sha256"] = slot.sha(changed)
        with tempfile.TemporaryDirectory() as directory, patch.object(slot, "read", side_effect=read):
            reviewed = Path(directory)
            with self.assertRaisesRegex(ValueError, "^retainer-output$"):
                self.install_retainer("N04", reviewed)
            self.assertEqual([], list(reviewed.iterdir()))

    def test_retainer_setup_and_exit_slots_require_whole_lines(self):
        template, _ = retainer_source.RETAINERS["N10"]
        for marker, error in (
            (retainer_source.RETAINER_SETUP_MARKER, "retainer-setup-marker"),
            (retainer_source.RETAINER_EXIT_MARKER, "retainer-exit-marker"),
        ):
            with self.subTest(marker=marker):
                line = b"\n" + marker + b"\n"
                changed = (ROOT / template).read_bytes().replace(line, b"\n# " + marker + b"\n")

                def read_source(rel):
                    return changed if rel == template else (ROOT / rel).read_bytes()

                with self.assertRaisesRegex(ValueError, f"^{error}$"):
                    retainer_source.materialize("N10", read_source)

    def test_dispatchers_match_all_seven_original_programs(self):
        cases = {*slot.CASES, *(case for case in ORIGINAL_DISPATCH_DIGESTS if case != "slot")}
        self.assertEqual(cases, set(dispatcher_source.DISPATCHERS))
        for case in sorted(cases):
            with self.subTest(case=case):
                expected = ORIGINAL_DISPATCH_DIGESTS["slot" if case in slot.CASES else case]
                self.assertEqual(expected, slot.sha(self.dispatch(case)))

    def test_dispatchers_reject_stale_template_and_prefix_pins(self):
        for case in ("N04", "N09", "N10", "N11", "N12", "N15", "N16"):
            template, _ = dispatcher_source.DISPATCHERS[case]
            for rel in (template, dispatcher_source.PREFIX):
                with self.subTest(case=case, source=rel), patch.dict(
                    self.capture["files"], {SOURCE_PREFIX + rel: {"sha256": "0" * 64}}
                ):
                    with self.assertRaisesRegex(
                        ValueError, "(installed-procedure|procedure-binding|current-procedure|resource-source)$"
                    ):
                        self.dispatch(case)

    def test_dispatcher_rejects_capture_bound_source_that_changes_the_full_script(self):
        prefix = ROOT / dispatcher_source.PREFIX
        changed = prefix.read_bytes() + b"# changed prefix\n"
        original = slot.read

        def read(path, *args, **kwargs):
            return changed if path == prefix else original(path, *args, **kwargs)

        self.capture["files"][SOURCE_PREFIX + dispatcher_source.PREFIX]["sha256"] = slot.sha(changed)
        with patch.object(slot, "read", side_effect=read):
            with self.assertRaisesRegex(ValueError, "^dispatcher-output$"):
                self.dispatch("N04")

    def test_wrong_rendered_pin_rejects_even_with_capture_bound_source_data(self):
        manifest = ROOT / fixture_source.MANIFEST
        cases = json.loads(manifest.read_bytes())
        cases["N05"]["scriptSha256"] = "0" * 64
        changed = json.dumps(cases).encode()
        original = slot.read

        def read(path, *args, **kwargs):
            return changed if path == manifest else original(path, *args, **kwargs)

        self.capture["files"][SOURCE_PREFIX + fixture_source.MANIFEST]["sha256"] = slot.sha(changed)
        with patch.object(slot, "read", side_effect=read):
            with self.assertRaisesRegex(ValueError, "checkpoint-template-output$"):
                self.materialize("N05")

    def test_slot_records_verify_captured_kernel_parser_and_restore_sibling_import(self):
        previous = types.ModuleType("check_kernel_record")
        path = slot.KERNEL_PARSER.relative_to(SOURCE_ROOT).as_posix()
        with patch.dict(sys.modules, {"check_kernel_record": previous}):
            for case in ("N04", "N05", "N06", "N07"):
                with self.subTest(case=case):
                    records = slot.load_records(case, self.capture, SOURCE_ROOT, deadline=time.monotonic() + 5)
                    if case in slot.INDEXED_CASES:
                        self.assertEqual(str(slot.KERNEL_PARSER), records.check_kernel_record.__code__.co_filename)
                    self.assertIs(previous, sys.modules["check_kernel_record"])
                    with patch.dict(self.capture["files"], {path: {"sha256": "0" * 64}}):
                        with self.assertRaisesRegex(ValueError, "source-module$"):
                            slot.load_records(case, self.capture, SOURCE_ROOT, deadline=time.monotonic() + 5)
                    self.assertIs(previous, sys.modules["check_kernel_record"])

    def test_n04_archive_uses_the_capture_verified_record_parser(self):
        deadline = time.monotonic() + 5
        modules = slot.slot_modules("N04", self.capture, SOURCE_ROOT, deadline=deadline)
        parser = modules["n04-record-data"]
        self.assertIs(modules["check_kernel_record"].check_kernel_record, parser.check_kernel_record)
        records = slot.load_records("N04", self.capture, SOURCE_ROOT, deadline=deadline)
        values = {"fixture-result.json": {}}
        source, base, entry = "a" * 40, "b" * 40, "c" * 64
        with patch.object(records, "inspect_archive", return_value=values), patch.object(
            modules["n04-archive-data"], "validate_n04_archive", side_effect=ValueError("parser-call")
        ) as validate:
            with self.assertRaisesRegex(ValueError, "^parser-call$"):
                records.validate(b"detached input", source=source, base=base, entry_sha=entry, modules=modules)
            validate.assert_called_once_with(values, records=parser, expected_source=source, expected_base=base)
        rel = SOURCE_PREFIX + "procedures/slot/n04/n04-record-data.py"
        with patch.dict(self.capture["files"], {rel: {"sha256": "0" * 64}}):
            with self.assertRaisesRegex(ValueError, "source-module$"):
                slot.slot_modules("N04", self.capture, SOURCE_ROOT, deadline=deadline)

    def test_slot_records_require_the_shared_parser_source_pins(self):
        for case, parser in (("None", slot.N03_RESULT_PARSER), ("N04", slot.RETAINED_ARCHIVE_PARSER),
                             ("N05", slot.OBSERVATION_FAILURE_PARSER)):
            with self.subTest(case=case, parser=parser.name):
                path = parser.relative_to(SOURCE_ROOT).as_posix()
                with patch.dict(self.capture["files"], {path: {"sha256": "0" * 64}}):
                    with self.assertRaisesRegex(ValueError, "source-module$"):
                        slot.load_records(case, self.capture, SOURCE_ROOT, deadline=time.monotonic() + 5)

    def test_failure_record_adapters_agree_with_the_pinned_n07_parser(self):
        deadline = time.monotonic() + 5
        n04 = slot.slot_modules("N04", self.capture, SOURCE_ROOT, deadline=deadline)["n04-record-data"]
        n05 = slot.load_records("N05", self.capture, SOURCE_ROOT, deadline=deadline)
        n07 = slot.slot_modules("N07", self.capture, SOURCE_ROOT, deadline=deadline)["n07-record-data"]

        valid = {
            "schema": "evidence-native-observation-failure-v4",
            "phase": "ServerRun",
            "error_kind": "Unknown",
            "diagnostic_code": None,
            "account_failure": None,
            "control_failure": None,
            "custody_failure": None,
        }
        missing_field = {key: value for key, value in valid.items() if key != "diagnostic_code"}
        invalid_enum = dict(valid, phase="UnknownPhase")
        for parser, validator, error in (
            ("N04", n04.validate_failure, "negative-fixture-data-rejected"),
            ("N05/N06", n05.validate_failure, "negative-fixture-data-rejected"),
            ("N07 standalone", n07.validate_failure, "N07_RECORDS_REJECTED"),
        ):
            with self.subTest(parser=parser):
                self.assertIs(valid, validator(valid))
                for malformed in (missing_field, invalid_enum):
                    with self.assertRaisesRegex(ValueError, f"^{error}$"):
                        validator(malformed)

    def test_slot_and_family_readers_match_on_canonical_retention(self):
        deadline = time.monotonic() + 5
        slot_records = slot.load_records("N04", self.capture, SOURCE_ROOT, deadline=deadline)
        family_reader = family.load(slot.RETAINED_ARCHIVE_PARSER, self.capture, SOURCE_ROOT, deadline=deadline)
        name = "retention-selection.json"
        selection = slot.canonical({
            "schema": "issue779-native-retention-selection-v1",
            "selection_status": "parent-empty",
            "data_file_count": 0,
            "data_bytes": 0,
            "missing_fixed_file_count": 0,
        })
        stream = io.BytesIO()
        with tarfile.open(fileobj=stream, mode="w:", format=tarfile.USTAR_FORMAT) as archive:
            entry = tarfile.TarInfo(name)
            entry.size = len(selection)
            entry.mode = 0o600
            archive.addfile(entry, io.BytesIO(selection))
        raw = stream.getvalue()

        self.assertEqual({name: selection}, slot_records.inspect_archive(raw)["_retained_raw"])
        self.assertEqual({name: selection}, family_reader.inspect_retention(raw, {name}, {}))
        with self.assertRaisesRegex(ValueError, "^negative-fixture-data-rejected$"):
            slot_records.inspect_archive(raw + b"\0")
        with self.assertRaisesRegex(ValueError, "^negative-fixture-data-rejected$"):
            family_reader.inspect_retention(raw + b"\0", {name}, {})

    def test_n09_evidence_loads_the_pinned_canonical_reader(self):
        deadline = time.monotonic() + 5
        capture_raw = binding.canonical(self.capture)
        build_raw = binding.canonical({"tool": {"files": {
            "ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll": {"sha256": "a" * 64},
        }}})
        context = {
            "source": "b" * 40, "selector": "N09", "generation": "c" * 32,
            "workflow_identity": "github-actions-1-1",
            "capture_sha256": binding.digest(capture_raw), "build_receipt_sha256": binding.digest(build_raw),
        }
        commands = [{
            "ordinal": i, "exit": 0, "waited": True, "group_absent": True, "forced_cleanup": False,
            "timed_out": False, "failure": None, "root_utility_cgroup_empty": True,
            "logs": [{"name": f"{i:02d}-{stream}.log", "bytes": 0, "sha256": binding.digest(b"")}
                     for stream in ("stdout", "stderr")],
        } for i in range(2)]
        empty_archive = bytes(tarfile.RECORDSIZE)
        evidence = binding.canonical({
            "schema": "issue779-checkpoint1-n09-evidence-v1", "source": context["source"],
            "selector": context["selector"], "generation": context["generation"],
            "workflow_identity": context["workflow_identity"], "source_capture_sha256": context["capture_sha256"],
            "build_receipt_sha256": context["build_receipt_sha256"], "base_revision": "d" * 40,
            "procedure_sha256": binding.digest(self.materialize("N09")),
            "archive_sha256": binding.digest(empty_archive), "archive_bytes": len(empty_archive),
            "commands": commands,
        })
        parser = SOURCE_PREFIX + "procedures/parsers/inspect_retained_archive.py"
        with patch.object(binding, "validate_build", return_value=self.capture):
            for sha, message in (
                ("0" * 64, "n09-source-module"),
                (self.capture["files"][parser]["sha256"], "negative-fixture-data-rejected"),
            ):
                with self.subTest(message=message), patch.dict(self.capture["files"], {parser: {"sha256": sha}}):
                    with self.assertRaisesRegex(ValueError, "^" + message + "$"):
                        n09.validate_evidence(context, evidence, capture_raw=capture_raw, build_raw=build_raw,
                                              archive_raw=empty_archive, deadline=deadline)

    def test_slot_archive_projection_preserves_decoded_and_raw_members(self):
        result_name = "logs/n03/result.json"
        selection_name = "retention-selection.json"
        decoded = {
            "fixture-result.json": {"status": "fixture"},
            result_name: {"status": "observation"},
            "logs/n03/worker-live.json": {"pid": 12},
            "logs/n03/broker-live.json": {"pid": 13},
            "logs/n03/broker-live-after.json": {"pid": 13},
        }
        members = {name: slot.canonical(value) for name, value in decoded.items()}
        members["fixture-stdout.log"] = b"stored as raw bytes"
        decoded[selection_name] = {
            "schema": "issue779-native-retention-selection-v1", "selection_status": "one-namespace",
            "data_file_count": len(members), "data_bytes": sum(map(len, members.values())),
            "missing_fixed_file_count": 0,
        }
        members[selection_name] = slot.canonical(decoded[selection_name])
        stream = io.BytesIO()
        with tarfile.open(fileobj=stream, mode="w:", format=tarfile.USTAR_FORMAT) as archive:
            for name, content in sorted(members.items()):
                entry = tarfile.TarInfo(name)
                entry.size = len(content)
                entry.mode = 0o600
                archive.addfile(entry, io.BytesIO(content))
        archive_bytes = stream.getvalue()
        expected = {**decoded, "n03-result-sha256": slot.sha(members[result_name]), "_retained_raw": members}
        for case in ("N04", "N05", "N06", "N07", "N08"):
            with self.subTest(case=case):
                records = slot.load_records(case, self.capture, SOURCE_ROOT, deadline=time.monotonic() + 5)
                self.assertEqual(expected, records.inspect_archive(archive_bytes))

    def test_n04_record_parser_keeps_the_64_kib_read_limit(self):
        with tempfile.TemporaryDirectory() as directory:
            source_root = Path(directory).resolve()
            fixture_root = source_root / "slot"
            record = fixture_root / "n04/n04-record-data.py"
            record.parent.mkdir(parents=True)
            raw = b" " * (64 * 1024 + 1)
            record.write_bytes(raw)
            capture = {"files": {"slot/n04/n04-record-data.py": {"sha256": slot.sha(raw)}}}
            with patch.object(slot, "HERE", fixture_root):
                with self.assertRaisesRegex(ValueError, "c1-slot-peer-file$"):
                    slot.load(record, capture, source_root, deadline=time.monotonic() + 5)

    def test_n08_installs_and_pins_shared_parsers_under_existing_names(self):
        with tempfile.TemporaryDirectory() as directory:
            reviewed = Path(directory)
            slot.additional_arguments("N08", {}, {}, None, self.capture, SOURCE_ROOT, reviewed,
                                      deadline=time.monotonic() + 5)
            pins = dict(line.split("\t") for line in (reviewed / "parser-pins.tsv").read_text().splitlines())
            for parser in (slot.KERNEL_PARSER, slot.CANCELLATION_PARSER):
                with self.subTest(parser=parser.name):
                    installed = reviewed / parser.name
                    raw = parser.read_bytes()
                    self.assertEqual(raw, installed.read_bytes())
                    self.assertEqual(0o444, installed.stat().st_mode & 0o777)
                    self.assertEqual(slot.sha(raw), pins[installed.name])

    def test_n09_shared_parser_sources_match_the_installed_digest_pins(self):
        expected = {
            "check_cancellation_records.py": "c45238cc3bd129a19af3d04dfa12bc83a82345b130e43f7296808ecee7e5cee6",
            "check_n09_records.py": "c4039008467aae0e7abbd82a85b7cf551b38c307f19d546236202a5d74b3647e",
        }
        for name, digest in expected.items():
            with self.subTest(parser=name):
                rel = n09.PARSER_SOURCES[name]
                raw = n09.read_pinned(rel, self.capture, "procedure-binding", deadline=time.monotonic() + 5)
                self.assertEqual(digest, slot.sha(raw))
                with patch.dict(self.capture["files"], {SOURCE_PREFIX + rel: {"sha256": "0" * 64}}):
                    with self.assertRaisesRegex(ValueError, "n09-procedure-binding$"):
                        n09.read_pinned(rel, self.capture, "procedure-binding", deadline=time.monotonic() + 5)
