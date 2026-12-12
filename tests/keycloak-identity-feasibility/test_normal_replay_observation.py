"""Protect marker-bound observations of the live replay Keycloak container."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock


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


if __name__ == "__main__":
    unittest.main()
