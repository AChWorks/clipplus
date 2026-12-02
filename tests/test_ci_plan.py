"""Exercise scope routing, merge-parent diff, and release-artifact eligibility."""
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("ci_plan", ROOT / "scripts/ci-plan.py")
ci = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ci)


class ScopeTests(unittest.TestCase):
    def test_informational_files(self):
        result = ci.plan(["README.md", "docs/PROJECT-SPEC.md", "docs/new/guide.md", "achworks.yaml", ".gitignore"])
        self.assertFalse(any(result.values()), result)

    def test_embedded_notices_are_not_documentation_only(self):
        result = ci.plan(["docs/licenses/index.txt"])
        self.assertEqual(result["native"], "notices")
        self.assertTrue(result["package"])
        self.assertEqual(result["lifecycle"], [])
        self.assertFalse(result["release"])

    def test_core_test_only(self):
        result = ci.plan(["tests/ClipPlus.Tests/StoreTests.cs", "README.md"])
        self.assertEqual({key for key, value in result.items() if value}, {"core"})

    def test_native_test_only(self):
        for path, suite in (("Program.PreservationMedia.cs", "clipboard"), ("Program.Width.cs", "ui")):
            with self.subTest(path=path):
                result = ci.plan(["tests/ClipPlus.WindowsSmoke/" + path])
                self.assertEqual(result["native"], suite)
                self.assertTrue(result["harness"])
                self.assertFalse(result["package"])
                self.assertFalse(result["fault"])
                self.assertFalse(result["core"])
                self.assertEqual(result["lifecycle"], [])

    def test_presentation_change_uses_packaged_runtime_not_installer_faults(self):
        result = ci.plan(["src/ClipPlus/PopupWindow.xaml"])
        self.assertEqual(result["native"], "ui")
        self.assertEqual(result["lifecycle"], ["runtime"])
        self.assertTrue(result["package"] and result["harness"])
        self.assertFalse(result["fault"] or result["benchmark"] or result["core"] or result["release"])

    def test_native_preservation_change(self):
        result = ci.plan(["src/ClipPlus/WindowsClipboard.Preservation.cs"])
        self.assertEqual(result["native"], "clipboard")
        self.assertEqual(result["lifecycle"], ["runtime"])
        self.assertFalse(result["fault"] or result["benchmark"])

    def test_persistent_data_change(self):
        result = ci.plan(["src/ClipPlus.Core/Preferences.cs"])
        self.assertTrue(result["core"] and result["fault"])
        self.assertEqual(result["native"], "ui")
        self.assertEqual(result["lifecycle"], ["runtime", "releases"])
        self.assertEqual(ci.plan(["src/ClipPlus.Core/ClipPayload.cs"])["native"], "clipboard,ui")
        self.assertFalse(result["release"] or result["benchmark"])

    def test_setup_change_and_mixed_change(self):
        result = ci.plan(["scripts/Setup.Common.ps1"])
        self.assertEqual(result["lifecycle"], ["candidate", "fresh-faults", "releases"])
        self.assertTrue(result["syntax"] and result["shortcut"] and result["fault"])
        self.assertFalse(result["core"] or result["native"] or result["benchmark"])
        mixed = ci.plan(["scripts/Setup.Common.ps1", "src/ClipPlus/PopupWindow.xaml", "README.md"])
        self.assertEqual(mixed["lifecycle"], result["lifecycle"])
        self.assertEqual(mixed["native"], "ui")
        self.assertFalse(mixed["release"])
        self.assertFalse(ci.plan(["scripts/Uninstall.ps1"])["shortcut"])

    def test_fixture_and_shortcut_tests_only(self):
        fixture = ci.plan(["tests/Get-UpgradeFixtures.ps1"])
        self.assertEqual(fixture["lifecycle"], ["releases"])
        self.assertTrue(fixture["syntax"] and fixture["fault"])
        shortcut = ci.plan(["tests/Shortcut-Completion-Smoke.ps1"])
        self.assertEqual({key for key, value in shortcut.items() if value}, {"syntax", "shortcut"})

    def test_icon_generator(self):
        icon = ci.plan(["scripts/Generate-Icon.py"])
        self.assertEqual({key for key, value in icon.items() if value}, {"icon"})
        asset = ci.plan(["src/ClipPlus/Assets/ClipPlus.ico"])
        self.assertTrue(asset["icon"])
        self.assertEqual(asset["native"], "ui")
        self.assertEqual(asset["lifecycle"], ["runtime"])

    def test_benchmark_is_opt_in_or_benchmark_change(self):
        for result in (ci.plan(mode="performance"), ci.plan(["tests/ClipPlus.WindowsSmoke/Program.Benchmark.cs"])):
            self.assertEqual({key for key, value in result.items() if value}, {"benchmark", "harness"})
        release = ci.plan(mode="release")
        self.assertFalse(release["benchmark"])
        self.assertTrue(ci.plan(mode="release", performance_base="a" * 40)["benchmark"])

    def test_release_and_unknown_scope(self):
        for result in (ci.plan(mode="release"), ci.plan(["Directory.Build.props"]),
                       ci.plan(["src/ClipPlus/NewSubsystem.cs"]), ci.plan([".github/workflows/ci.yml"])):
            self.assertEqual(result["native"], "clipboard,notices,ui")
            self.assertEqual(result["lifecycle"], ["candidate", "fresh-faults", "releases"])
            self.assertTrue(all(result[k] for k in ("core", "package", "harness", "fault", "syntax", "shortcut", "release")))
        self.assertEqual({key for key, value in ci.plan(["tests/test_ci_plan.py"]).items() if value}, {"routing"})

    def test_effective_merge_diff_preserves_deleted_and_renamed_paths(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            def git(*args):
                return subprocess.check_output(["git", "-c", "user.name=CI fixture", "-c", "user.email=ci@example.invalid", *args], cwd=path)
            git("init", "-q", "-b", "main")
            (path / "src").mkdir()
            (path / "src/old.cs").write_text("original")
            (path / "src/deleted.cs").write_text("remove me")
            (path / "README.md").write_text("readme")
            git("add", ".")
            git("commit", "-qm", "base")
            git("checkout", "-qb", "feature")
            git("mv", "src/old.cs", "src/new.cs")
            git("rm", "-q", "src/deleted.cs")
            git("commit", "-qm", "feature")
            git("checkout", "-q", "main")
            (path / "README.md").write_text("base-only change")
            git("commit", "-qam", "base advance")
            git("merge", "-q", "--no-ff", "feature", "-m", "synthetic merge")
            previous = Path.cwd()
            try:
                os.chdir(path)
                self.assertEqual(set(ci.changed_paths()), {"src/old.cs", "src/new.cs", "src/deleted.cs"})
            finally:
                os.chdir(previous)


if __name__ == "__main__":
    unittest.main()
