#!/usr/bin/env python3
"""Select checks from the effective change; unknown inputs get full coverage."""
import argparse
import json
import os
import subprocess

# Only these files are known not to be consumed by a build or test.
# Keep the workflow path filters in sync. docs/licenses is a build input.
DOCUMENTATION = frozenset({
    "README.md", "achworks.yaml", ".gitignore",
})
NATIVE = {"clipboard", "ui", "notices"}
INSTALL = {"installer", "upgrades", "syntax", "shortcut"}
RELEASE = {"core", "package", "installer", "upgrades", "syntax", "shortcut"} | NATIVE
FULL = RELEASE | {"routing"}
UI_TESTS = {
    "Program.Categories.cs", "Program.DelayedInput.cs", "Program.Glass.cs",
    "Program.InputProbe.cs", "Program.Quick.cs", "Program.Width.cs",
}
CLIPBOARD_TESTS = {"Program.Preservation.cs", "Program.PreservationMedia.cs"}
UI_FILES = {
    "HistoryList.cs", "OutsideClickMonitor.cs",
    "ShortcutManager.cs", "FloatingIconWindow.xaml", "FloatingIconWindow.xaml.cs",
}
PACKAGE_FILES = {"ClipPlus.csproj", "AssemblyInfo.cs", "app.manifest", "FodyWeavers.xml"}


def checks_for(path):
    if path == "tests/test_ci_plan.py":
        return {"routing"}
    if path.startswith(".github/workflows/"):
        return FULL | {"benchmark"}
    if path == "LICENSE" or path.startswith("docs/licenses/"):
        return {"notices", "package"}
    if path in DOCUMENTATION or path.startswith("docs/"):
        return set()
    if path == "scripts/Generate-Icon.py" or path == "src/ClipPlus/Assets/ClipPlus.svg":
        return {"icon"}
    if path == "src/ClipPlus.Core/ClipPlus.Core.csproj":
        return set(RELEASE)
    if path == "src/ClipPlus.Core/ClipPayload.cs":
        return {"core", "clipboard", "ui", "runtime", "upgrades"}
    if path in {"src/ClipPlus.Core/ClipStore.cs", "src/ClipPlus.Core/Preferences.cs",
                "src/ClipPlus.Core/SqlitePlatform.cs"}:
        return {"core", "ui", "runtime", "upgrades"}
    if path.startswith("src/ClipPlus.Core/"):
        return set(FULL)
    if path.startswith("src/ClipPlus/"):
        name = path.removeprefix("src/ClipPlus/")
        if name in PACKAGE_FILES:
            # Target/framework, dependencies and package identity affect the
            # executable, installer and embedded notices.
            return NATIVE | INSTALL | {"package", "core"}
        if name == "ThirdPartyNotices.cs":
            return {"notices", "package"}
        if name in {"StartupTask.cs", "StateDirectory.cs"}:
            return {"ui", "runtime"} | INSTALL
        if name == "WindowsClipboard.Preservation.cs":
            return {"clipboard", "runtime"}
        if name in {"WindowsClipboard.cs", "ImagePreview.cs"} or name.startswith("WindowsClipboard."):
            return {"clipboard", "ui", "runtime"}
        if name.startswith("PopupWindow.") or name == "PopupWindow.xaml" or name in UI_FILES:
            # UI smoke also exercises shortcut, image and native capture interaction.
            return {"ui", "runtime"}
        if name.startswith("Assets/"):
            return {"icon", "ui", "runtime"}
        if name == "App.xaml":
            return {"ui", "runtime"}
        if name in {"App.xaml.cs", "Native.cs", "FrameworkCompatibility.cs"}:
            return NATIVE | INSTALL | {"runtime"}
        return set(FULL)
    if path.startswith("tests/ClipPlus.Tests/"):
        return {"core"}
    if path.startswith("tests/ClipPlus.WindowsSmoke/"):
        name = path.removeprefix("tests/ClipPlus.WindowsSmoke/")
        if name in UI_TESTS:
            return {"ui"}
        if name in CLIPBOARD_TESTS:
            return {"clipboard"}
        if name == "Program.Benchmark.cs":
            return {"benchmark"}
        if name == "InstalledFlow.Preservation.cs":
            return {"runtime"}
        if name == "InstalledFlow.Quick.cs":
            # Also contains the independent target used by native WPF smoke.
            return {"runtime", "ui"}
        if name == "Program.Profiles.cs":
            return {"installer", "upgrades"}
        # Main dispatch, shared helpers and harness project feed every consumer.
        return NATIVE | {"installer", "upgrades", "benchmark"}
    if path == "tests/Get-UpgradeFixtures.ps1":
        return {"upgrades", "syntax"}
    if path == "tests/Shortcut-Completion-Smoke.ps1":
        return {"shortcut", "syntax"}
    if path == "tests/Install-Smoke.ps1":
        return {"installer", "upgrades", "syntax"}
    if path == "scripts/Build-Package.ps1" or path.startswith("installer/"):
        return {"package", "installer", "upgrades", "syntax"}
    if path in {"scripts/Install.ps1", "scripts/Uninstall.ps1", "scripts/Invoke-Setup.ps1"}:
        return {"installer", "upgrades", "syntax"}
    if path in {"scripts/Setup.Common.ps1", "scripts/UserShortcut.ps1"}:
        return set(INSTALL)
    return set(FULL)


def plan(paths=(), mode="pr", performance_base=""):
    if mode == "release":
        selected = set(RELEASE)
    elif mode == "performance":
        selected = {"benchmark"}
    elif mode == "pr":
        selected = set().union(*(checks_for(path) for path in paths))
    else:
        raise ValueError(f"Unknown validation mode: {mode}")
    if performance_base:
        selected.add("benchmark")
    lifecycle = []
    if "installer" in selected:
        lifecycle += ["candidate", "fresh-faults"]
    elif "runtime" in selected:
        lifecycle += ["runtime"]
    if "upgrades" in selected:
        lifecycle += ["releases"]
    native = sorted(NATIVE & selected)
    package = "package" in selected or bool(lifecycle)
    harness = bool(native or lifecycle or "benchmark" in selected)
    # Only complete functional qualification can publish the verified artifact.
    release = RELEASE <= selected
    outputs = {name: name in selected for name in ("core", "syntax", "shortcut", "icon", "benchmark", "routing")}
    outputs.update(native=",".join(native), lifecycle=lifecycle, package=package,
                   harness=harness, fault=bool({"candidate", "fresh-faults", "releases"} & set(lifecycle)),
                   release=release)
    return outputs


def changed_paths():
    # GitHub checks out the synthetic merge commit for pull_request. Compare
    # the actual tested tree to its first (base) parent. Include both paths
    # of renames and deletions; do not infer scope from the last commit.
    raw = subprocess.check_output(["git", "diff", "--name-only", "--no-renames", "-z", "HEAD^1", "HEAD"])
    return [os.fsdecode(path) for path in raw.split(b"\0") if path]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=("pr", "release", "performance"), default="pr")
    parser.add_argument("--performance-base", default="")
    args = parser.parse_args()
    paths = changed_paths() if args.mode == "pr" else []
    result = plan(paths, args.mode, args.performance_base)
    print(json.dumps({"paths": paths, "checks": result}, indent=2))
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as stream:
            for name, value in result.items():
                encoded = value if isinstance(value, str) else json.dumps(value, separators=(",", ":"))
                stream.write(f"{name}={encoded}\n")


if __name__ == "__main__":
    main()
