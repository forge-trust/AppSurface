"""Keep the replay fixture image pins aligned."""

import importlib.util
from pathlib import Path
import tempfile
import unittest

import memory_fixture
from replay_environment import FIXTURE_SDK_IMAGE, keycloak_fixture_image


def load_fixture_module(name, filename):
    path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class NormalReplayFixturePinTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.runner = load_fixture_module("normal_fixture_runner", "run-normal-supervised.py")
        cls.legacy = load_fixture_module("legacy_fixture_bootstrap", "prime-legacy-volume.py")

    def test_tagged_and_digest_only_forms_come_from_the_fixture_release(self):
        self.assertEqual(
            "quay.io/keycloak/keycloak@sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669",
            keycloak_fixture_image(tagged=False),
        )
        self.assertEqual(
            "quay.io/keycloak/keycloak:26.7.2@sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669",
            keycloak_fixture_image(tagged=True),
        )

    def test_runner_and_historical_uid_bootstrap_use_the_shared_pin(self):
        self.assertEqual(keycloak_fixture_image(tagged=False), self.runner.KEYCLOAK_IMAGE)
        self.assertEqual(keycloak_fixture_image(tagged=True), self.runner.KEYCLOAK_IMAGE_TAGGED)
        self.assertEqual(keycloak_fixture_image(tagged=False), self.legacy.KEYCLOAK_IMAGE)

    def test_sdk_image_pin_is_shared_by_all_container_fixtures(self):
        capture = load_fixture_module("public_capture_fixture", "run-public-capture.py")
        self.assertEqual(
            "mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b",
            FIXTURE_SDK_IMAGE,
        )
        self.assertEqual(FIXTURE_SDK_IMAGE, capture.SDK)
        self.assertEqual(FIXTURE_SDK_IMAGE, memory_fixture.SDK)
        self.assertEqual(FIXTURE_SDK_IMAGE, self.legacy.RUNTIME_IMAGE)

    def test_only_tunnel_case_requires_tunnel_proof(self):
        tunnel_cases = {scenario for scenario, expectation in self.runner.CASE_EXPECTATIONS.items()
                        if expectation.tunnel_proof}
        self.assertEqual({"skoolit-tunnel"}, tunnel_cases)

    def test_tunnel_theme_input_binds_the_browser_edit_to_the_staged_stylesheet(self):
        with tempfile.TemporaryDirectory() as scratch:
            case = Path(scratch)
            inputs = {}
            theme = self.runner.add_tunnel_theme_input(self.runner.CASE_EXPECTATIONS["skoolit-tunnel"], case, inputs)
            directory = case / "theme"
            self.assertEqual(str(directory), inputs["ThemeDirectory"])
            self.assertEqual(keycloak_fixture_image(tagged=True), inputs["ThemeImageReference"])

            properties = dict(line.split("=", 1) for line in (directory / "login/theme.properties").read_text().splitlines())
            declaration = theme.browser_input()
            stylesheet = directory / "login/resources" / properties["styles"]
            self.assertEqual(stylesheet, Path(declaration["CssPath"]))
            self.assertEqual(f'/* {declaration["InitialMarker"]} */\n', stylesheet.read_text())
            self.assertEqual(theme.edited_marker, declaration["EditedMarker"])
            self.assertNotEqual(declaration["InitialMarker"], declaration["EditedMarker"])

            for scenario in ("skoolit-fresh", "skoolit-unapproved-issuer"):
                with self.subTest(scenario=scenario):
                    other_inputs = {}
                    self.assertIsNone(self.runner.add_tunnel_theme_input(
                        self.runner.CASE_EXPECTATIONS[scenario], case, other_inputs,
                    ))
                    self.assertEqual({}, other_inputs)


if __name__ == "__main__":
    unittest.main()
