"""Exercise scope routing, merge-parent diff, and release-artifact eligibility."""
import json
import importlib.util
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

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
        for path, suite in (("Program.Clipboard.cs", "clipboard"), ("Program.Width.cs", "ui"), ("Program.UI.cs", "ui"), ("Program.Notices.cs", "notices")):
            with self.subTest(path=path):
                result = ci.plan(["tests/ClipPlus.WindowsSmoke/" + path])
                self.assertEqual(result["native"], suite)
                self.assertTrue(result["harness"])
                self.assertFalse(result["package"])
                self.assertFalse(result["fault"])
                self.assertFalse(result["core"])
                self.assertEqual(result["lifecycle"], [])

    def test_image_fixture_consumers(self):
        for name in ("Program.Preservation.cs", "Program.PreservationMedia.cs"):
            path = "tests/ClipPlus.WindowsSmoke/" + name
            result = ci.plan([path])
            self.assertEqual(result["native"], "clipboard")
            self.assertEqual(result["lifecycle"], ["runtime"])
            self.assertTrue({"clipboard", "runtime", "installer"} <= ci.input_checks(path, evidence=True))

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
                self.assertEqual(set(ci.effective_changes()[0]), {"src/old.cs", "src/new.cs", "src/deleted.cs"})
            finally:
                os.chdir(previous)


class ContentTests(unittest.TestCase):
    XAML = """<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
        <Window.Resources><ResourceDictionary/></Window.Resources>
        <StackPanel>
            <Button x:Name="ClearButton" Content="Clear" AutomationProperties.Name="Clear recent items"/>
            <Button ToolTip="Close (Esc)"/>
            <TextBlock x:Name="SearchPlaceholder" Text="Search clipboard..."/>
            <TextBlock Text="&#xE721;" FontFamily="Segoe MDL2 Assets"/>
            <TextBox x:Name="SearchBox" Height="34"/>
        </StackPanel>
    </Window>"""

    @staticmethod
    def pair(path, before, after):
        return dict(path=path, before=before, after=after)

    def test_csharp_comments_and_directives(self):
        pairs = [
            self.pair("src/ClipPlus/Native.cs", 'class A { int X = 1; }',
                      '// Added documentation\nclass A { /* note */ int X = 1; }'),
            self.pair("src/ClipPlus/ShortcutManager.cs", '#if NETFRAMEWORK\nclass A { int X=1; }\n#else\nclass A { int X=2; }\n#endif',
                      '#if NETFRAMEWORK\n// note\nclass A { int X=1; }\n#else\n// note\nclass A { int X=2; }\n#endif'),
            self.pair("src/ClipPlus/WindowsClipboard.cs", 'class A { string X = "//old"; }',
                      'class A { string X = "//new"; }'),
            self.pair("src/ClipPlus.Core/SqlitePlatform.cs", '#if NETFRAMEWORK\nclass A { int X=1; }\n#else\nclass A { int X=2; }\n#endif',
                      '#if NETFRAMEWORK\nclass A { int X=1; }\n#else\nclass A { int X=3; }\n#endif'),
            self.pair("src/ClipPlus/StateDirectory.cs", '#if CUSTOM\nclass A { int X=1; }\n#endif',
                      '#if CUSTOM\nclass A { int X=2; }\n#endif'),
            self.pair("src/ClipPlus/StartupTask.cs", '#if NETFRAMEWORK\nclass A {}\n#endif',
                      '#if !NETFRAMEWORK\nclass A {}\n#endif'),
            self.pair("src/ClipPlus/HistoryList.cs", 'class A { string X = """\n//old\n"""; }',
                      'class A { string X = """\n//new\n"""; }'),
            self.pair("src/ClipPlus/ImagePreview.cs", '// ordinary\nclass A {}',
                      '// <auto-generated/>\nclass A {}'),
        ]
        self.assertEqual(ci.equivalent_sources(pairs), {pairs[0]["path"], pairs[1]["path"]})

    def test_csharp_display_copy_and_functional_strings(self):
        path = "src/ClipPlus/PopupWindow.Quick.cs"
        original = 'class A { void M() { EmptyLabel.Text = ready ? "No items" : "No matches"; } }'
        self.assertEqual(ci.equivalent_sources([self.pair(path, original,
            original.replace("No items", "Nothing saved").replace("No matches", "Nothing found"))]), {path})
        for changed in (original.replace("No matches", "No items"),
                        original.replace("No matches", ""),
                        original.replace("ready ?", "!ready ?"),
                        original.replace("EmptyLabel.Text", "SearchBox.Text"),
                        original.replace('"No matches"', 'GetMessage()')):
            self.assertEqual(ci.equivalent_sources([self.pair(path, original, changed)]), set())
        pairs = [
            self.pair("src/ClipPlus/PopupWindow.xaml.cs", 'class A { void M() { SearchPlaceholder.Text = "Find"; } }',
                      'class A { void M() { SearchPlaceholder.Text = "Search"; } }'),
            self.pair("src/ClipPlus/App.xaml.cs", 'class A { void M() { SearchPlaceholder.Text = "Find"; } }',
                      'class A { void M() { SearchPlaceholder.Text = "Search"; } }'),
            self.pair("src/ClipPlus.Core/ClipStore.cs", 'class A { bool M(string name) => name == "Pinned"; }',
                      'class A { bool M(string name) => name == "Other"; }'),
        ]
        self.assertEqual(ci.equivalent_sources(pairs), {pairs[0]["path"]})

    def test_powershell_comments_requirements_and_literals(self):
        pairs = [
            self.pair("scripts/Install.ps1", '#Requires -Version 7.0\nWrite-Host "ready"\n',
                      '#Requires -Version 7.0\n# note\nWrite-Host "ready" # changed\n'),
            self.pair("scripts/Setup.Common.ps1", '#Requires -Version 7.0\nWrite-Host "ready"',
                      '#Requires -Version 5.1\nWrite-Host "ready"'),
            self.pair("scripts/Uninstall.ps1", '$s = @\'\n# old\n\'@\n', '$s = @\'\n# new\n\'@\n'),
            self.pair("scripts/UserShortcut.ps1", 'Write-Host "ready" "next"\n',
                      'Write-Host "ready"\n"next"\n'),
            self.pair("scripts/Invoke-Setup.ps1", "# SIG # Begin signature block\n# old\n# SIG # End signature block",
                      "# SIG # Begin signature block\n# new\n# SIG # End signature block"),
        ]
        self.assertEqual(ci.equivalent_sources(pairs), {pairs[0]["path"]})

    def test_xml_and_python_comments_and_copy(self):
        path = "src/ClipPlus/PopupWindow.xaml"
        original = self.XAML
        for changed in (original.replace('Content="Clear"', 'Content="Clear recent"'),
                        original.replace('Content="Clear"', 'Content="\u067e\u0627\u06a9\u200c\u0633\u0627\u0632\u06cc"'),
                        original.replace('Text="Search clipboard..."', 'Text="Search copied text..."'),
                        original.replace('ToolTip="Close (Esc)"', 'ToolTip="Dismiss (Esc)"'),
                        original.replace('<Window.Resources>', '<Window.Resources>\n<!-- note -->')):
            self.assertEqual(ci.equivalent_sources([self.pair(path, original, changed)]), {path})
        for changed in (original.replace('Content="Clear"', 'Content="{Binding Clear}"'),
                        original.replace('Content="Clear"', 'Content="_Clear"'),
                        original.replace('AutomationProperties.Name="Clear recent items"', 'AutomationProperties.Name="Erase"'),
                        original.replace('Text="&#xE721;"', 'Text="&#xE722;"'),
                        original.replace('Height="34"', 'Height="35"'),
                        original.replace('x:Name="SearchBox"', 'x:Name="SearchBox2"')):
            self.assertEqual(ci.equivalent_sources([self.pair(path, original, changed)]), set())
        pairs = [
            self.pair("Directory.Build.props", '<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>',
                      '<Project>\n<!-- note -->\n<PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>'),
            self.pair("src/ClipPlus.Core/ClipPlus.Core.csproj", '<Project><Version>1</Version></Project>', '<Project><Version>2</Version></Project>'),
            self.pair("scripts/Generate-Icon.py", '# note\nx = "# not a comment"\n', '# other\nx = "# not a comment"\n'),
            self.pair("scripts/example.py", 'x = "# old"\n', 'x = "# new"\n'),
            self.pair("scripts/example2.py", '#coding: utf-8\nx=1\n', '#coding: latin-1\nx=1\n'),
            self.pair("src/ClipPlus/app.manifest", '<?xml version="1.0"?><assembly/>',
                      '<?xml version="1.0"?><?tool changed?><assembly/>'),
        ]
        self.assertEqual(ci.equivalent_sources(pairs), {pairs[0]["path"], pairs[2]["path"]})

    def test_actual_git_content_diff_mode_and_mixed(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            def git(*args):
                return subprocess.check_output(["git", "-c", "user.name=Fixture", "-c", "user.email=test@example.invalid", *args], cwd=path)
            git("init", "-q", "-b", "main")
            (path / "src/ClipPlus").mkdir(parents=True)
            (path / "src/ClipPlus.Core").mkdir(parents=True)
            (path / "scripts").mkdir()
            xaml = path / "src/ClipPlus/PopupWindow.xaml"
            source = path / "src/ClipPlus.Core/ClipPayload.cs"
            script = path / "scripts/Install.ps1"
            xaml.write_text(self.XAML)
            source.write_text("class A { int X=1; }\n")
            script.write_bytes(b"\xef\xbb\xbfWrite-Host 'ready'\n")
            (path / "README.md").write_text("before")
            git("add", ".")
            git("commit", "-qm", "base")
            xaml.write_text(xaml.read_text().replace('Content="Clear"', 'Content="Clear recent"'))
            source.write_text("// comment\nclass A { int X=2; }\n")
            script.write_bytes(b"Write-Host 'ready'\n")
            (path / "README.md").write_text("after")
            git("commit", "-qam", "mixed")
            previous = Path.cwd()
            try:
                os.chdir(path)
                functional, copy = ci.effective_changes("HEAD^", "HEAD")
                self.assertEqual(set(functional), {"src/ClipPlus.Core/ClipPayload.cs", "scripts/Install.ps1"})
                self.assertEqual(copy, ["src/ClipPlus/PopupWindow.xaml"])
                git("update-index", "--chmod=+x", "src/ClipPlus/PopupWindow.xaml")
                git("commit", "-qm", "mode")
                self.assertEqual(ci.effective_changes("HEAD^", "HEAD"), (["src/ClipPlus/PopupWindow.xaml"], []))
            finally:
                os.chdir(previous)


class EvidenceTests(unittest.TestCase):
    @staticmethod
    def job(name, status="success", steps=()):
        return dict(name=name, conclusion=status,
                    steps=[dict(name=n, conclusion=s) for n, s in steps])

    def test_only_actually_executed_successful_groups(self):
        jobs = [self.job("Core tests (Windows)", "skipped"),
                self.job("Selected native Windows checks", steps=[
                    ("Native clipboard smoke", "success"), ("Native ui smoke", "skipped"),
                    ("Native notices smoke", "success")]),
                self.job("Lifecycle (candidate)"), self.job("Lifecycle (fresh-faults)", "failure"),
                self.job("Lifecycle (releases)", "cancelled")]
        self.assertEqual(ci.passed_checks(jobs), {"clipboard", "notices", "runtime"})
        jobs += [self.job("Lifecycle (fresh-faults)"), self.job("Lifecycle (releases)")]
        self.assertEqual(ci.passed_checks(jobs), {"clipboard", "notices", "runtime", "installer", "upgrades"})

    def test_impact_and_release_gate(self):
        self.assertEqual(ci.invalidated_checks(["tests/ClipPlus.Tests/StoreTests.cs"]), {"core"})
        self.assertEqual(ci.invalidated_checks(["src/ClipPlus/PopupWindow.xaml"]),
                         {"ui", "runtime", "installer", "package", "benchmark", "upgrades"})
        self.assertIn("upgrades", ci.invalidated_checks(["src/ClipPlus.Core/Preferences.cs"]))
        self.assertNotIn("core", ci.requested_checks(["src/ClipPlus/ClipPlus.csproj"]))
        self.assertEqual(ci.plan([".github/workflows/ci.yml"], reused=ci.RELEASE | {"benchmark","routing"}),
                         ci.plan([]))
        self.assertFalse(ci.plan([".github/workflows/ci.yml"], reused={"core"})["release"])
        self.assertTrue(ci.plan(mode="release", reused=ci.RELEASE)["release"])
        self.assertTrue(ci.plan(["docs/data.json"])["release"])
        generated = ["src/ClipPlus/Assets/ClipPlusIcon.xaml"]
        self.assertEqual({k for k,v in ci.plan(nonfunctional=generated).items() if v}, {"icon"})
        self.assertEqual(ci.invalidated_checks([], generated), {"icon"})

    def test_benchmark_reuse_tracks_measured_inputs_not_normal_selection(self):
        benchmark = "tests/ClipPlus.WindowsSmoke/Program.Benchmark.cs"
        measured = (
            "src/ClipPlus.Core/ClipPayload.cs", "src/ClipPlus.Core/ClipStore.cs",
            "src/ClipPlus.Core/Preferences.cs", "src/ClipPlus.Core/SqlitePlatform.cs",
            "src/ClipPlus.Core/ClipPlus.Core.csproj", "src/ClipPlus/ClipPlus.csproj",
            "src/ClipPlus/PopupWindow.xaml", "src/ClipPlus/PopupWindow.xaml.cs",
            "src/ClipPlus/PopupWindow.Quick.cs", "src/ClipPlus/PopupWindow.Categories.cs",
            "src/ClipPlus/PopupWindow.Floating.cs", "src/ClipPlus/FloatingIconWindow.xaml",
            "src/ClipPlus/HistoryList.cs", "src/ClipPlus/OutsideClickMonitor.cs",
            "src/ClipPlus/Native.cs", "src/ClipPlus/ImagePreview.cs",
            "src/ClipPlus/App.xaml", "src/ClipPlus/Assets/ClipPlusIcon.xaml",
            "Directory.Build.props", "tests/ClipPlus.WindowsSmoke/InstalledFlow.cs",
            "tests/ClipPlus.WindowsSmoke/Program.cs",
        )
        for path in measured:
            with self.subTest(path=path):
                prior = {"benchmark", "core"}
                selected = ci.requested_checks([benchmark, path])
                with patch.object(ci, "effective_changes", return_value=([path], [])):
                    reusable = prior & ci.unaffected_checks("previous", "current", selected)
                self.assertNotIn("benchmark", reusable)
                self.assertTrue(ci.plan([benchmark, path], reused=reusable)["benchmark"])
                # Shared harness edits request their own benchmark; ordinary
                # product/build inputs do not acquire that obligation.
                if not path.startswith("tests/"):
                    self.assertFalse(ci.plan([path])["benchmark"])
        for path in ("README.md", "tests/ClipPlus.Tests/StoreTests.cs",
                     "tests/ClipPlus.WindowsSmoke/Program.UI.cs",
                     "tests/ClipPlus.WindowsSmoke/Program.Clipboard.cs",
                     "scripts/Install.ps1", "tests/Get-UpgradeFixtures.ps1"):
            with self.subTest(unrelated=path):
                selected = ci.requested_checks([benchmark, path])
                with patch.object(ci, "effective_changes", return_value=([path], [])):
                    reusable = {"benchmark"} & ci.unaffected_checks("previous", "current", selected)
                self.assertEqual(reusable, {"benchmark"})
                self.assertFalse(ci.plan([benchmark, path], reused=reusable)["benchmark"])

    def test_upgrade_reuse_tracks_runtime_startup_and_profile_inputs(self):
        upgrade = "tests/Get-UpgradeFixtures.ps1"
        startup = (
            "src/ClipPlus/WindowsClipboard.cs", "src/ClipPlus/WindowsClipboard.Preservation.cs",
            "src/ClipPlus/ShortcutManager.cs", "src/ClipPlus/PopupWindow.xaml",
            "src/ClipPlus/PopupWindow.xaml.cs", "src/ClipPlus/FloatingIconWindow.xaml.cs",
            "src/ClipPlus/App.xaml", "src/ClipPlus/App.xaml.cs",
            "src/ClipPlus/Native.cs", "src/ClipPlus/StartupTask.cs",
            "src/ClipPlus/StateDirectory.cs", "src/ClipPlus.Core/ClipStore.cs",
            "src/ClipPlus.Core/Preferences.cs", "scripts/Setup.Common.ps1",
        )
        for path in startup:
            with self.subTest(path=path):
                selected = ci.requested_checks([upgrade, path, "tests/ClipPlus.WindowsSmoke/Program.Notices.cs"])
                # Prior upgrade and notice evidence: retain unrelated notice
                # evidence unless this input really affects it.
                with patch.object(ci, "effective_changes", return_value=([path], [])):
                    reusable = {"upgrades", "notices"} & ci.unaffected_checks("previous", "current", selected)
                self.assertNotIn("upgrades", reusable)
                self.assertEqual("notices" in reusable, "notices" not in ci.input_checks(path, evidence=True))
                self.assertIn("releases", ci.plan([upgrade, path], reused=reusable)["lifecycle"])
        for path in ("src/ClipPlus/WindowsClipboard.cs", "src/ClipPlus/ShortcutManager.cs",
                     "src/ClipPlus/PopupWindow.xaml", "src/ClipPlus/WindowsClipboard.Preservation.cs"):
            self.assertEqual(ci.plan([path])["lifecycle"], ["runtime"])
        for path in ("README.md", "tests/ClipPlus.Tests/StoreTests.cs",
                     "tests/ClipPlus.WindowsSmoke/Program.Clipboard.cs",
                     "tests/ClipPlus.WindowsSmoke/Program.UI.cs",
                     "tests/ClipPlus.WindowsSmoke/InstalledFlow.Quick.cs",
                     "tests/ClipPlus.WindowsSmoke/InstalledFlow.Preservation.cs"):
            with self.subTest(unrelated=path):
                selected = ci.requested_checks([upgrade, path])
                with patch.object(ci, "effective_changes", return_value=([path], [])):
                    reusable = {"upgrades"} & ci.unaffected_checks("previous", "current", selected)
                self.assertEqual(reusable, {"upgrades"})
                self.assertNotIn("releases", ci.plan([upgrade, path], reused=reusable)["lifecycle"])

    def test_benchmark_copy_changes_are_stricter_than_functional_reuse(self):
        # Real Git changes and the production parsers, with both an existing
        # benchmark and upgrade obligation. No product code is executed.
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)
            def git(*args):
                return subprocess.check_output(["git", "-c", "user.name=Fixture",
                    "-c", "user.email=test@example.invalid", *args], cwd=path)
            git("init", "-q", "-b", "main")
            ui = path / "src/ClipPlus"
            ui.mkdir(parents=True)
            xaml = ui / "PopupWindow.xaml"
            cs = ui / "PopupWindow.Quick.cs"
            xaml.write_text(ContentTests.XAML)
            source = 'class A { void M() { SearchPlaceholder.Text = "Find"; } }\n'
            cs.write_text(source)
            git("add", ".")
            git("commit", "-qm", "previous successful evidence")
            previous = git("rev-parse", "HEAD").decode().strip()
            cwd = Path.cwd()
            try:
                os.chdir(path)
                requested = {"benchmark", "upgrades", "core", "ui"}
                xaml.write_text(ContentTests.XAML.replace("<Window.Resources>", "<Window.Resources><!-- note -->"))
                cs.write_text("// comment only\n" + source)
                git("commit", "-qam", "comments")
                self.assertEqual(ci.unaffected_checks(previous, "HEAD", requested), requested)
                xaml.write_text(xaml.read_text().replace('Content="Clear"', 'Content="Clear recent history"'))
                git("commit", "-qam", "display copy")
                self.assertEqual(ci.effective_changes(previous, "HEAD")[0], [])
                self.assertEqual(ci.unaffected_checks(previous, "HEAD", requested), requested - {"benchmark"})
                self.assertEqual(ci.unaffected_checks(previous, "HEAD", requested - {"benchmark"}), requested - {"benchmark"})
                xaml.write_text(ContentTests.XAML)
                cs.write_text(source.replace('"Find"', '"Find pinned items"'))
                git("commit", "-qam", "C# display copy")
                self.assertEqual(ci.effective_changes(previous, "HEAD")[0], [])
                self.assertEqual(ci.unaffected_checks(previous, "HEAD", requested), requested - {"benchmark"})
                cs.write_text(source)
                xaml.write_text(ContentTests.XAML.replace('Height="34"', 'Height="35"'))
                git("commit", "-qam", "measured layout change")
                self.assertEqual(ci.unaffected_checks(previous, "HEAD", requested), {"core"})
            finally:
                os.chdir(cwd)

    def test_upgrade_snapshot_reuse_rejects_changed_release_or_asset(self):
        # Exercise the same manifest-only comparison used by CI. These are
        # synthetic IDs/hashes, not real release fixtures.
        fixture = dict(Version="v1.2.3", ReleaseId=12, SetupHash="a"*64,
                       ExeHash="b"*64, SetupChecksumHash="c"*64, ExeChecksumHash="d"*64)
        current = [fixture, dict(fixture, Version="v1.2.2", ReleaseId=11),
                   dict(fixture, Version="v1.2.1", ReleaseId=10)]
        def check(previous):
            def command(args, **kwargs):
                if args[0] == "pwsh":
                    target = Path(args[args.index("-FixtureDirectory") + 1])
                    manifest = current
                else:
                    target = Path(args[args.index("-D") + 1])
                    manifest = previous
                target.mkdir(parents=True)
                if manifest is not None:
                    (target / "fixtures.json").write_text(json.dumps(manifest))
                return subprocess.CompletedProcess(args, 0)
            with patch.object(ci.subprocess, "run", side_effect=command):
                return ci.matching_upgrades(123, "owner/repo", [None])
        self.assertTrue(check(current))
        self.assertFalse(check(current[1:]))
        self.assertFalse(check([dict(fixture, Version="v1.2.4", ReleaseId=13), *current[:2]]))
        for field in ("ReleaseId", "SetupHash", "ExeHash", "SetupChecksumHash", "ExeChecksumHash"):
            with self.subTest(field=field):
                value = 99 if field == "ReleaseId" else "e"*64
                self.assertFalse(check([dict(fixture, **{field: value}), *current[1:]]))
        self.assertFalse(check(None))

    def test_prior_identity_is_bound_to_pr_base_and_repository(self):
        pr = {"number": 8}
        run = {"id": 4, "event": "pull_request", "status": "completed", "path": ".github/workflows/ci.yml",
               "head_sha": "head", "repository": {"id": 1}, "head_repository": {"id": 1},
               "pull_requests": [{"number": 8, "base": {"sha": "new-base", "repo": {"id": 1}},
                                  "head": {"sha": "new-head", "repo": {"id": 1}}}]}
        self.assertTrue(ci.eligible_run(run, pr, 5, 1))
        self.assertFalse(ci.eligible_run(run, pr, 4, 1))
        self.assertFalse(ci.eligible_run(run, {"number": 9}, 5, 1))
        self.assertFalse(ci.eligible_run(dict(run, head_repository={"id": 2}), pr, 5, 1))

    def test_recorded_context_proves_original_base_tree_and_attempt(self):
        expected = dict(repo=1, pr=8, base="base", head="head", tree="tree",
                        run=4, attempt=1)
        marker = "2026-01-01T00:00:00Z CI_SCOPE_CONTEXT " + json.dumps(expected)
        jobs = [dict(name="Select affected checks", conclusion="success", id=10)]
        with patch.object(ci.subprocess, "check_output", return_value=marker.encode()):
            self.assertTrue(ci.prior_context_matches("owner/repo", jobs, expected))
            for change in (dict(base="new-base"), dict(head="new-head"),
                           dict(tree="new-tree"), dict(attempt=2), dict(pr=9)):
                self.assertFalse(ci.prior_context_matches(
                    "owner/repo", jobs, dict(expected, **change)))
            self.assertFalse(ci.prior_context_matches("owner/repo", [], expected))
        self.assertIsNone(ci.recorded_context(marker + "\n" + marker))
        self.assertIsNone(ci.recorded_context("no marker"))
        self.assertIsNone(ci.recorded_context("2026-01-01T00:00:00Z CI_SCOPE_CONTEXT {"))

    def test_parser_unavailable_never_exempts_source(self):
        pair = {"path": "src/ClipPlus/Native.cs", "before": "class A {}", "after": "// note\nclass A {}"}
        with patch.object(ci.subprocess, "check_output", side_effect=FileNotFoundError("pwsh")):
            self.assertEqual(ci.equivalent_sources([pair]), set())


if __name__ == "__main__":
    unittest.main()
