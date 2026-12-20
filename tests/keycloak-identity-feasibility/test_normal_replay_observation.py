"""Protect the replay's marker-bound container and AppHost trace observations."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock

from replay_environment import prepared_file_manifest


def load_driver():
    path = Path(__file__).with_name("run-normal-supervised.py")
    spec = importlib.util.spec_from_file_location("normal_replay_observation_driver", path)
    driver = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(driver)
    return driver


class LiveKeycloakObservationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.driver = load_driver()

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.marker_path = Path(scratch.name) / "active.json"
        self.owner_id = "a" * 32
        self.daemon_id = "fixture-daemon"
        self.volume_name = "fixture-volume"
        self.container_id = "b" * 64
        self.inspect = Mock()

    def marker(self):
        return {
            "OwnerId": self.owner_id,
            "DaemonId": self.daemon_id,
            "VolumeName": self.volume_name,
            "Containers": [{
                "Name": "renamed-away-from-the-generated-owner-name",
                "Id": self.container_id,
                "Role": "keycloak",
            }],
        }

    def inspected_container(self, *, owner_id=None, container_id=None):
        return {
            "Id": self.container_id if container_id is None else container_id,
            "Name": "/renamed-keycloak-container",
            "Config": {"Labels": {"appsurface.run": self.owner_id if owner_id is None else owner_id}},
            "State": {"Running": True},
        }

    def observe(self, marker, inspected=None):
        self.marker_path.write_text(json.dumps(marker))
        self.inspect.reset_mock()
        self.inspect.return_value = json.dumps([inspected])
        return self.driver.observe_live_keycloak(
            self.marker_path,
            owner_id=self.owner_id,
            daemon_id=self.daemon_id,
            volume_name=self.volume_name,
            inspect_container=self.inspect,
        )

    def test_uses_the_recorded_full_id_when_the_container_name_differs(self):
        container_id, item = self.observe(self.marker(), self.inspected_container())

        self.assertEqual(self.container_id, container_id)
        self.assertEqual(self.container_id, item["Id"])
        self.inspect.assert_called_once_with(self.container_id)

    def test_rejects_inspected_container_with_a_different_owner_label(self):
        with self.assertRaisesRegex(ValueError, "recorded owner"):
            self.observe(self.marker(), self.inspected_container(owner_id="another-owner"))

        self.inspect.assert_called_once_with(self.container_id)

    def test_rejects_marker_identity_mismatch_before_inspect(self):
        for field in ("OwnerId", "DaemonId", "VolumeName"):
            with self.subTest(field=field):
                marker = self.marker()
                marker[field] = "different"
                with self.assertRaisesRegex(ValueError, "marker identity"):
                    self.observe(marker)
                self.inspect.assert_not_called()

    def test_rejects_missing_or_malformed_recorded_id_before_inspect(self):
        for container_id in (None, "short-id"):
            with self.subTest(container_id=container_id):
                marker = self.marker()
                marker["Containers"][0]["Id"] = container_id
                with self.assertRaisesRegex(ValueError, "full Keycloak container ID"):
                    self.observe(marker)
                self.inspect.assert_not_called()

    def test_rejects_ambiguous_keycloak_role_before_inspect(self):
        marker = self.marker()
        marker["Containers"] *= 2

        with self.assertRaisesRegex(ValueError, "exactly one Keycloak container"):
            self.observe(marker)

        self.inspect.assert_not_called()

    def test_rejects_a_stopped_or_differently_inspected_container(self):
        for item in (
            {**self.inspected_container(), "State": {"Running": False}},
            self.inspected_container(container_id="c" * 64),
        ):
            with self.subTest(item=item):
                with self.assertRaises(ValueError):
                    self.observe(self.marker(), item)
                self.inspect.assert_called_once_with(self.container_id)


class AcceptanceHostTraceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.driver = load_driver()

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.host = self.root / "copied closure" / "host"
        self.host.mkdir(parents=True)
        self.dotnet = self.root / "pinned sdk" / "dotnet"
        self.framework = self.dotnet.parent / "shared/Microsoft.NETCore.App/10.0.13"
        self.assembly = self.host / self.driver.NORMAL_REPLAY_APPHOST_DLL
        self.lines = [
            f"  probe type=framework dir=[{self.framework}] fx_level=1",
            f"    Probed deps dir and matched '{self.assembly}'",
            f"Property APP_CONTEXT_BASE_DIRECTORY = {self.host}/",
            "Property PROBING_DIRECTORIES = ",
            f"Property TRUSTED_PLATFORM_ASSEMBLIES = {self.assembly}:{self.framework}/System.Runtime.dll:",
            f"Launch host: {self.dotnet}, app: {self.assembly}, argc: 1, args: --help,",
        ]

    def assertions(self, lines):
        check = Mock()
        self.driver.check_acceptance_host_trace("\n".join(lines), self.host, self.dotnet, check)
        return dict(call.args for call in check.call_args_list)

    def test_accepts_only_the_staged_host_and_selected_runtime(self):
        self.assertEqual({
            "host-probes-copied-closure": True,
            "host-no-checkout-or-shared-cache-probes": True,
        }, self.assertions(self.lines))

    def test_rejects_an_external_probe_even_when_the_copied_host_was_loaded(self):
        checkout = self.root / "checkouts" / "local development"
        neighbor = self.host.with_name("host-sibling")
        cases = [
            f"    Probed deps dir and matched '{checkout}/Other.dll'",
            f"  probe type=lookup dir=[{checkout}]",
            f"Property PROBING_DIRECTORIES = {checkout}:",
            f"Property TRUSTED_PLATFORM_ASSEMBLIES = {neighbor}/Other.dll:",
        ]
        for line in cases:
            with self.subTest(line=line):
                result = self.assertions([*self.lines, line])
                self.assertTrue(result["host-probes-copied-closure"])
                self.assertFalse(result["host-no-checkout-or-shared-cache-probes"])

    def test_rejects_a_probe_under_the_staged_host_that_follows_a_foreign_link(self):
        foreign = self.root / "other"
        foreign.mkdir()
        link = self.host / "outside"
        link.symlink_to(foreign, target_is_directory=True)
        result = self.assertions([*self.lines, f"Additional probe dir: {link}"])
        self.assertFalse(result["host-no-checkout-or-shared-cache-probes"])

    def test_requires_the_apphost_launch_and_probe_directory_property(self):
        result = self.assertions(self.lines[:3])
        self.assertFalse(result["host-probes-copied-closure"])
        self.assertFalse(result["host-no-checkout-or-shared-cache-probes"])


class PreparedClosureObservationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.driver = load_driver()

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name) / "host"
        self.root.mkdir()
        self.assembly = self.root / "Host.dll"
        self.assembly.write_bytes(b"prepared assembly")
        self.manifest = prepared_file_manifest(self.root)

    def test_accepts_only_the_original_names_and_bytes(self):
        self.assertEqual(self.manifest, self.driver.verify_prepared_closure(self.root, self.manifest))
        self.assembly.write_bytes(b"changed assembly")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.driver.verify_prepared_closure(self.root, self.manifest)
        self.assembly.write_bytes(b"prepared assembly")
        self.assembly.rename(self.root / "Renamed.dll")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.driver.verify_prepared_closure(self.root, self.manifest)

    def test_rejects_extra_files_and_links_even_when_original_bytes_match(self):
        extra = self.root / "extra.dll"
        extra.write_bytes(b"extra assembly")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.driver.verify_prepared_closure(self.root, self.manifest)
        extra.unlink()
        extra.symlink_to(self.assembly)
        with self.assertRaisesRegex(ValueError, "symbolic link"):
            self.driver.verify_prepared_closure(self.root, self.manifest)


if __name__ == "__main__":
    unittest.main()
