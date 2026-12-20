import importlib.util
import json
from pathlib import Path
import tempfile
import unittest


class ReplayCaseExpectationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name("run-normal-supervised.py")
        spec = importlib.util.spec_from_file_location("run_normal_supervised", path)
        cls.driver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.driver)

    def test_every_selected_case_has_one_expectation(self):
        driver = self.driver
        selected = set(driver.DEFAULT_CASES) | set(driver.POST_SEED_CASES)
        for name, profile in driver.ACCEPTANCE_PROFILES.items():
            with self.subTest(profile=name):
                self.assertEqual(len(profile.scenarios), len(set(profile.scenarios)))
            selected.update(profile.scenarios)
        self.assertEqual(selected, set(driver.CASE_EXPECTATIONS))
        self.assertIn("success", driver.DEFAULT_CASES)
        self.assertEqual(driver.MANAGED_READBACK_CASES, selected.difference(driver.DEFAULT_CASES))

    def test_acceptance_profiles_preserve_fixture_modes_and_case_order(self):
        legacy_scenarios = ("legacy-missing", "legacy-repeat", "legacy-moved", "legacy-explicit")
        self.assertEqual({
            "neutral": (("neutral-fresh", "neutral-repeat"), "neutral", None, False),
            "skoolit": (
                ("skoolit-fresh", "skoolit-repeat", "skoolit-google", "skoolit-google-removed",
                 "skoolit-seed-failure", "skoolit-google-id-only", "skoolit-google-secret-only",
                 "skoolit-unapproved-issuer"),
                "skoolit", None, False,
            ),
            "cold": (("neutral-fresh",), "neutral", None, True),
            "legacy": (legacy_scenarios, "neutral", "generated", False),
            "legacy-uid1000": (legacy_scenarios, "neutral", "uid1000", False),
            "tunnel": (("skoolit-tunnel", "skoolit-unapproved-issuer"), "skoolit", None, False),
        }, {
            name: (profile.scenarios, profile.fixture, profile.legacy_volume, profile.measure_cold_login)
            for name, profile in self.driver.ACCEPTANCE_PROFILES.items()
        })

        expectations = self.driver.CASE_EXPECTATIONS
        plan = self.driver.LegacyCasePlan
        self.assertEqual({
            "legacy-missing": plan(prime_volume=True),
            "legacy-repeat": plan(contender="legacy-explicit"),
            "legacy-moved": plan(use_moved_volume=True),
            "legacy-explicit": plan(contender="legacy-repeat"),
        }, {name: expectations[name].legacy for name in legacy_scenarios})

    def test_startup_evidence_and_host_exit_are_independent(self):
        driver = self.driver
        expected = {
            "neutral-fresh": (driver.StartupOutcome.WEB_READY, 0, None, False),
            "uncertain-stop": (driver.StartupOutcome.WEB_READY, 1, None, True),
            "public-secret": (driver.StartupOutcome.PUBLIC_INPUT_REJECTED, 1, "ASKEYC028", False),
            "skoolit-seed-failure": (driver.StartupOutcome.SEED_FAILED, 1, None, False),
            "skoolit-google-id-only": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC027", False),
            "skoolit-google-secret-only": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC027", False),
            "skoolit-unapproved-issuer": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC001", False),
            "legacy-missing": (driver.StartupOutcome.MISSING_VOLUME, 1, "ASKEYC028", False),
            "legacy-moved": (driver.StartupOutcome.MISSING_VOLUME, 1, "ASKEYC028", False),
            "drift-client": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
            "drift-mapper": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
            "drift-broker": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
        }
        for name, (startup, exit_code, diagnostic, retains_owner) in expected.items():
            with self.subTest(name=name):
                case = driver.CASE_EXPECTATIONS[name]
                self.assertEqual(
                    (startup, exit_code, diagnostic, retains_owner),
                    (case.startup, case.exit_code, case.diagnostic, case.retains_owner),
                )

    def test_public_input_rejection_requires_host_code_and_same_run_observation(self):
        driver = self.driver
        diagnostic = driver.CASE_EXPECTATIONS["public-secret"].diagnostic
        verify = driver.public_input_rejected_before_publication
        host_result = {"Code": "ASKEYC028"}
        with tempfile.TemporaryDirectory() as temporary:
            case = Path(temporary)
            run_directory = case / "owned-run"
            public_config = run_directory / "public" / "config.json"
            observation = case / "lifecycle-public-input-rejected.json"
            self.assertFalse(verify(case, host_result, diagnostic))
            (case / "registration.json").write_text(json.dumps({"RunDirectory": str(run_directory)}))
            self.assertFalse(verify(case, host_result, diagnostic))
            public_config.parent.mkdir(parents=True)
            self.assertFalse(verify(case, host_result, diagnostic))
            observation.write_text(str(case / "another-run"))
            self.assertFalse(verify(case, host_result, diagnostic))
            observation.write_text(str(run_directory))
            self.assertFalse(verify(case, None, diagnostic))
            self.assertFalse(verify(case, {"Code": "ASKEYC027"}, diagnostic))
            self.assertTrue(verify(case, host_result, diagnostic))
            public_config.write_text("{}")
            self.assertFalse(verify(case, host_result, diagnostic))
