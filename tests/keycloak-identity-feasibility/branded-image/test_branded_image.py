"""Exercise the real wrapper with a test-owned replacement for kc.sh."""

import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import stat
import subprocess
import sys
import tempfile
import unittest


FIXTURE = Path(__file__).resolve().parent
KC_EXEC = 'exec /opt/keycloak/bin/kc.sh "$@"'
PUBLIC_SETTINGS = {
    "APPSURFACE_PRIVACY_URL": "https://orchard.example/privacy/",
    "APPSURFACE_TERMS_URL": "https://orchard.example/terms/",
    "APPSURFACE_SUPPORT_URL": "https://help.orchard.example/support/",
}


class BrandedEntrypointTests(unittest.TestCase):
    fixture = FIXTURE
    settings = PUBLIC_SETTINGS
    destination = "/opt/keycloak/bin/appsurface-entrypoint.sh"

    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix="orchard fixture ")
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.marker = self.root / "invoked"
        self.injected = self.root / "injected"
        recorder = self.root / "record arguments.py"
        recorder.write_text(
            "import json, os, sys\n"
            f"with open({str(self.marker)!r}, 'a', encoding='utf-8') as marker:\n"
            "    marker.write('invoked\\n')\n"
            "links = {k: v for k, v in os.environ.items() if k.endswith('_URL')}\n"
            "print(json.dumps({'args': sys.argv[1:], 'pid': os.getpid(), 'links': links}))\n"
            "sys.exit(19 if sys.argv[1:] == ['stand-in-failure'] else 0)\n",
            encoding="utf-8",
        )
        stand_in = self.root / "kc stand-in.sh"
        stand_in.write_text(
            f'#!/bin/sh\nexec {shlex.quote(sys.executable)} {shlex.quote(str(recorder))} "$@"\n',
            encoding="utf-8",
        )
        stand_in.chmod(0o700)

        original = self.fixture / "entrypoint.sh"
        source = original.read_text(encoding="utf-8")
        self.assertTrue(source.startswith("#!/bin/sh\n"))
        self.assertTrue(os.access(original, os.X_OK))
        self.assertEqual(1, source.count(KC_EXEC))
        self.assertEqual(1, source.count("/opt/keycloak/bin/kc.sh"))
        # Only the fixed executable path changes in the isolated test copy.
        self.wrapper = self.root / "entrypoint.sh"
        self.wrapper.write_text(
            source.replace("/opt/keycloak/bin/kc.sh", shlex.quote(str(stand_in)), 1),
            encoding="utf-8",
        )
        self.wrapper.chmod(stat.S_IMODE(original.stat().st_mode))

    def environment(self):
        return {"PATH": os.defpath, "LC_ALL": "C", **self.settings}

    def run_wrapper(self, environment, *args):
        return subprocess.run(
            [str(self.wrapper), *args],
            env=environment,
            capture_output=True,
            text=True,
            timeout=5,
            check=False,
        )

    def assert_rejected(self, environment, setting):
        result = self.run_wrapper(environment, "start")
        self.assertEqual(64, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertEqual(f"{setting} is missing or invalid.\n", result.stderr)
        self.assertFalse(self.marker.exists())
        self.assertFalse(self.injected.exists())

    def test_valid_settings_exec_and_preserve_arguments(self):
        args = [
            "start",
            "--hostname=https://orchard.example/",
            "",
            "two words",
            "line one\nline two",
            f"$(touch {shlex.quote(str(self.injected))})",
            "*",
        ]
        with subprocess.Popen(
            [str(self.wrapper), *args],
            env=self.environment(),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
        ) as process:
            try:
                stdout, stderr = process.communicate(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()
                process.communicate()
                raise
            self.assertEqual(0, process.returncode)
            self.assertEqual("", stderr)
            receipt = json.loads(stdout)
            self.assertEqual(self.settings, receipt["links"])
            self.assertEqual(args, receipt["args"])
            self.assertEqual(process.pid, receipt["pid"])
        self.assertEqual("invoked\n", self.marker.read_text(encoding="utf-8"))
        self.assertFalse(self.injected.exists())

    def test_child_exit_status_is_preserved(self):
        result = self.run_wrapper(self.environment(), "stand-in-failure")
        self.assertEqual(19, result.returncode)
        self.assertEqual("", result.stderr)
        self.assertEqual(["stand-in-failure"], json.loads(result.stdout)["args"])

    def test_each_required_setting_rejects_missing_and_empty_values(self):
        for setting in self.settings:
            for missing in (True, False):
                with self.subTest(setting=setting, missing=missing):
                    environment = self.environment()
                    if missing:
                        del environment[setting]
                    else:
                        environment[setting] = ""
                    self.assert_rejected(environment, setting)

    def test_each_setting_rejects_malformed_and_sensitive_values_without_disclosure(self):
        for setting, approved in self.settings.items():
            invalid = (
                "not-a-url",
                approved.replace("https://", "http://"),
                approved.upper(),
                approved + " ",
                approved + "\n",
                approved.rstrip("/"),
                approved + "?token=synthetic-secret",
                approved + "#synthetic-secret",
                "https://user:synthetic-secret@orchard.example/privacy/",
                "https://orchard.example.attacker.example/privacy/",
                f"$(touch {shlex.quote(str(self.injected))})",
            )
            for index, value in enumerate(invalid):
                with self.subTest(setting=setting, case=index):
                    environment = self.environment()
                    environment[setting] = value
                    self.assert_rejected(environment, setting)

    def test_fixture_manifest_matches_the_wrapper_contract(self):
        manifest = json.loads((self.fixture / "fixture.json").read_text(encoding="utf-8"))
        self.assertEqual(1, manifest["schema_version"])
        self.assertEqual(self.settings, manifest["public_settings"])
        expected = {"source": "entrypoint.sh", "destination": self.destination, "exec": "/opt/keycloak/bin/kc.sh"}
        if self.fixture != FIXTURE:
            expected["sha256"] = hashlib.sha256((self.fixture / "entrypoint.sh").read_bytes()).hexdigest()
        self.assertEqual(expected, manifest["entrypoint"])
        for field in ("protects", "fails_when", "no_claim"):
            with self.subTest(field=field):
                self.assertTrue(manifest[field])


class HarborEntrypointTests(BrandedEntrypointTests):
    fixture = FIXTURE / "harbor"
    settings = {
        "HARBOR_PRIVACY_URL": "https://legal.harbor.example/privacy/",
        "HARBOR_TERMS_URL": "https://legal.harbor.example/terms/",
        "HARBOR_SUPPORT_URL": "https://desk.harbor.example/support/",
    }
    destination = "/opt/keycloak/bin/harbor-entrypoint.sh"

    def test_pins_and_login_override_match_the_reviewed_fixture(self):
        manifest = json.loads((self.fixture / "fixture.json").read_text(encoding="utf-8"))
        for member in ("template_baseline", "entrypoint"):
            pin = manifest[member]
            self.assertEqual(pin["sha256"], hashlib.sha256((self.fixture / pin["source"]).read_bytes()).hexdigest())

        baseline = manifest["template_baseline"]
        self.assertEqual("synthetic", baseline["kind"])
        self.assertEqual("login/login.ftl", baseline["theme_path"])
        self.assertEqual("/opt/keycloak/themes/harbor/login", manifest["theme"]["destination"])
        theme = self.fixture / manifest["theme"]["source"]
        properties = (theme / "theme.properties").read_text(encoding="utf-8")
        self.assertEqual(list(self.settings), re.findall(r"\$\{env\.(\w+)\}", properties))
        original = (self.fixture / baseline["source"]).read_text(encoding="utf-8")
        override = (theme / "login.ftl").read_text(encoding="utf-8")
        self.assertEqual(original, re.sub(r'    <nav class="harbor-links".*?</nav>\n', "", override, flags=re.S))
        self.assertIn('<#ftl output_format="HTML" auto_esc=true>', override)
        self.assertEqual(
            [("privacyUrl", "Privacy"), ("termsUrl", "Terms"), ("supportUrl", "Support")],
            re.findall(r'<a href="\$\{properties\.([A-Za-z]+)\?esc\}">([^<]+)</a>', override),
        )
        self.assertFalse((theme / "footer.ftl").exists())
        css = (theme / "resources/css/acceptance.css").read_text(encoding="utf-8")
        self.assertTrue(css.startswith("/* harbor-first */"))


class BrandedThemeFixtureTests(unittest.TestCase):
    def test_theme_inherits_login_and_binds_only_the_public_footer_links(self):
        manifest = json.loads((FIXTURE / "fixture.json").read_text(encoding="utf-8"))
        theme = FIXTURE / manifest["theme"]["source"]
        properties = {}
        for line in (theme / "theme.properties").read_text(encoding="utf-8").splitlines():
            if not line or line.startswith("#"):
                continue
            key, value = line.split("=", 1)
            self.assertNotIn(key, properties)
            properties[key] = value

        self.assertEqual("keycloak", properties["parent"])
        self.assertEqual("${env.APPSURFACE_PRIVACY_URL}", properties["privacyUrl"])
        self.assertEqual("${env.APPSURFACE_TERMS_URL}", properties["termsUrl"])
        self.assertEqual("${env.APPSURFACE_SUPPORT_URL}", properties["supportUrl"])
        self.assertEqual(["css/login.css", "css/acceptance.css"], properties["styles"].split())
        stylesheet = theme / "resources" / "css" / "acceptance.css"
        self.assertIn(".orchard-footer", stylesheet.read_text(encoding="utf-8"))
        self.assertFalse((theme / "login.ftl").exists())

        footer = (theme / "footer.ftl").read_text(encoding="utf-8")
        self.assertIn('<#ftl output_format="HTML" auto_esc=true>', footer)
        self.assertIn("<#macro content>", footer)
        self.assertEqual(
            [("privacyUrl", "Privacy"), ("termsUrl", "Terms"), ("supportUrl", "Support")],
            re.findall(r'<a href="\$\{properties\.([A-Za-z]+)\?esc\}">([^<]+)</a>', footer),
        )
        self.assertIn('class="orchard-footer"', footer)

    def test_baseline_has_the_matching_theme_path_and_no_live_links(self):
        manifest = json.loads((FIXTURE / "fixture.json").read_text(encoding="utf-8"))
        baseline = manifest["template_baseline"]
        self.assertEqual("synthetic", baseline["kind"])
        self.assertEqual("login/footer.ftl", baseline["theme_path"])
        self.assertEqual("baseline/" + baseline["theme_path"], baseline["source"])
        content = (FIXTURE / baseline["source"]).read_text(encoding="utf-8")
        self.assertIn("<#macro content>", content)
        self.assertNotIn("properties.", content)
        self.assertNotIn("https://", content)


if __name__ == "__main__":
    unittest.main()
