"""Detached worker identity controls; no filesystem, process or native authority."""

import copy
import json
import unittest

from procedures.parsers.check_slot_identity import require_slot_identity

from .slot_test_support import ACCOUNT_IDS, GENERATION, STAGE, digest, encode, slot_identity


def update_kernel(inputs, edit):
    value = json.loads(inputs["kernel_raw"])
    edit(value)
    return {**inputs, "kernel_raw": encode(value, lf=True)}


def rebind(inputs, descriptor):
    """Keep the READY digest valid so rejection must come from the descriptor contract."""
    raw = descriptor if isinstance(descriptor, bytes) else encode(descriptor)
    return update_kernel({**inputs, "descriptor_raw": raw}, lambda value: value["ready"].update(
        descriptor_sha256=digest(raw)))


class SlotIdentityControls(unittest.TestCase):
    def assert_rejected(self, inputs):
        with self.assertRaisesRegex(ValueError, "^slot-identity-data-rejected$"):
            require_slot_identity(**inputs)

    def test_n05_and_n06_records_bind_current_descriptor_and_kernel_receipt(self):
        for case, diagnostic in (("N05", b"directory allocation failure\n"),
                                 ("N06", b"symlink allocation failure\n")):
            with self.subTest(case=case):
                inputs = slot_identity(diagnostic)
                self.assertEqual(json.loads(inputs["descriptor_raw"]), require_slot_identity(**inputs))

    def test_deadline_must_match_the_serialized_utc_descriptor_even_with_a_rebound_digest(self):
        inputs = slot_identity()
        descriptor = json.loads(inputs["descriptor_raw"])
        self.assertEqual("2026-06-28T12:00:00+00:00", require_slot_identity(**inputs)["job_deadline_utc"])
        for deadline in ("2026-06-28T12:00:00Z", "2026-06-28T12:00:00", "2026-06-28T12:00:00+01:00",
                         "2026-06-28T12:00:00.1+00:00", "2026-02-30T12:00:00+00:00"):
            with self.subTest(deadline=deadline):
                self.assert_rejected(rebind(inputs, dict(descriptor, job_deadline_utc=deadline)))

    def test_rejects_descriptor_policy_parent_and_closed_shape_substitution(self):
        inputs = slot_identity()
        self.assert_rejected({**inputs, "policy_sha256": "e" * 64})
        bad_parent = dict(inputs["parent"], inode=inputs["parent"]["inode"] + 1)
        self.assert_rejected({**inputs, "parent": bad_parent})
        duplicate = inputs["descriptor_raw"][:-1] + b',"worker_pid":123}'
        self.assert_rejected(rebind(inputs, duplicate))
        descriptor = json.loads(inputs["descriptor_raw"])
        descriptor["extra"] = False
        self.assert_rejected(rebind(inputs, descriptor))
        descriptor = json.loads(inputs["descriptor_raw"])
        descriptor["output_parent_identity"]["gid"] += 1
        self.assert_rejected(rebind(inputs, descriptor))

    def test_locks_descriptor_to_the_private_fixture_paths_and_request(self):
        cases = (
            ("tool_root", STAGE + "/other-tool"),
            ("subject_root", STAGE + "/other-subject"),
            ("dotnet_path", STAGE + "/tool/dotnet"),
            ("dotnet_path", STAGE + "/runtime/other"),
            ("policy_file", STAGE + "/tool/other.json"),
            ("output_parent", "/run/appsurface-evidence-" + GENERATION + "/other"),
            ("socket_path", "/run/appsurface-evidence-" + GENERATION + "/output/control.sock"),
            ("descriptor_path", "/run/appsurface-evidence-" + GENERATION + "/worker/descriptor.json"),
            ("paths", ["docs/other.md"]),
            ("observation_profile_ids", ["conservative"]),
            ("observation_producer_ids", ["producer"]),
            ("admission_seconds", 30),
            ("start_seconds", 31),
            ("collection_seconds", 10.0),
            ("cleanup_seconds", 5),
            ("stopping_seconds", 60),
            ("diff_file", STAGE + "/subject/change.patch"),
            ("diff_sha256", "e" * 64),
            ("solution", "/var/lib/appsurface-evidence-fixture/" + "2" * 32 + "/subject/a.sln"),
        )
        for key, replacement in cases:
            with self.subTest(key=key):
                inputs = slot_identity()
                descriptor = json.loads(inputs["descriptor_raw"])
                descriptor[key] = replacement
                self.assert_rejected(rebind(inputs, descriptor))

    def test_rejects_other_fixture_even_if_the_descriptor_digest_matches(self):
        inputs = slot_identity()
        descriptor = json.loads(inputs["descriptor_raw"].replace(STAGE.encode(), STAGE.replace(GENERATION, "2" * 32).encode()))
        self.assert_rejected(rebind(inputs, descriptor))
        descriptor = json.loads(inputs["descriptor_raw"])
        descriptor["output_parent_identity"]["uid"] = float(ACCOUNT_IDS[0])
        self.assert_rejected(rebind(inputs, descriptor))

    def test_binds_live_process_start_identity_ready_descriptor_and_actual_stream_bytes(self):
        inputs = slot_identity()
        self.assert_rejected(update_kernel(inputs, lambda value: value["process"].update(starttime_ticks=987655)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["ready"].update(descriptor_sha256="f" * 64)))
        self.assert_rejected({**inputs, "stderr": b"different joined bytes\n"})
        live = dict(inputs["live"], cgroup="0::/system.slice/other.service")
        self.assert_rejected({**inputs, "live": live})
        live = dict(inputs["live"], exact_worker_arguments=False)
        self.assert_rejected({**inputs, "live": live})

    def test_rejects_unsettled_or_signal_terminal_and_any_trusted_acceptance(self):
        inputs = slot_identity()
        self.assert_rejected(update_kernel(inputs, lambda value: value["cgroup"].update(populated=True)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["cgroup"].update(frozen=True)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["terminal"].update(exec_main_code=2)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["terminal"].update(exec_main_status=0)))
        self.assert_rejected(update_kernel(inputs, lambda value: value.update(native_acceptance=True)))
        self.assert_rejected(update_kernel(inputs, lambda value: value.update(native_authority=True)))

    def test_accepts_absent_settled_cgroup_and_rejects_bad_stream_or_live_shape(self):
        inputs = slot_identity()
        absent = {"exists": False, "populated": None, "frozen": None, "device_major": None,
                  "device_minor": None, "inode": None}
        settled = update_kernel(inputs, lambda value: value.update(cgroup=absent))
        self.assertEqual(json.loads(inputs["descriptor_raw"]), require_slot_identity(**settled))
        self.assert_rejected(update_kernel(inputs, lambda value: value["pumps"]["stderr"].update(eof=False)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["pumps"]["stderr"].update(discarded_bytes=1)))
        self.assert_rejected(update_kernel(inputs, lambda value: value["pumps"]["stderr"].update(failure="Io")))
        live = copy.deepcopy(inputs["live"])
        live["uid4"] = "65010:65010:65010:65010:65010"
        self.assert_rejected({**inputs, "live": live})
        self.assert_rejected({**inputs, "kernel_raw": inputs["kernel_raw"].rstrip(b"\n")})
        self.assert_rejected({**inputs, "stdout": b"unexpected worker output"})
        self.assert_rejected({**inputs, "stderr": b""})


if __name__ == "__main__":
    unittest.main()
