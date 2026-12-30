#!/usr/bin/env python3
"""Select checks from the effective change; unknown inputs get full coverage."""
import argparse
import io
import json
import os
import re
from pathlib import Path
import subprocess
import sys
import tempfile
import tokenize
import unicodedata
import xml.etree.ElementTree as ET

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
    "Program.InputProbe.cs", "Program.Quick.cs", "Program.Width.cs", "Program.UI.cs",
}
UI_FILES = {
    "HistoryList.cs", "OutsideClickMonitor.cs",
    "FloatingIconWindow.xaml", "FloatingIconWindow.xaml.cs",
}
PACKAGE_FILES = {"ClipPlus.csproj", "AssemblyInfo.cs", "app.manifest", "FodyWeavers.xml"}


def input_checks(path, *, evidence=False):
    """Direct selection and additional consumers of the same changed input.

    Evidence-only consumers invalidate an existing obligation; they do not
    introduce new automatic benchmark/rolling-upgrade obligations.
    """
    def impact(requested, *additional):
        if not evidence:
            return requested
        affected = requested | set(additional)
        # A candidate lifecycle exercises the packaged runtime. Changes to
        # installer/package inputs also affect existing release upgrades.
        if affected & {"installer", "package"}:
            affected |= {"installer", "runtime", "package", "upgrades"}
        elif "runtime" in affected:
            affected |= {"installer", "package"}
        return affected

    def runtime_product(requested, *, measured=False):
        # Candidate startup, capture and WPF initialization run against both
        # existing released profiles and fresh profiles. The benchmark builds
        # its own PopupWindow and in-memory Core store, without the installer.
        additional = ("upgrades", "benchmark") if measured else ("upgrades",)
        return impact(requested, *additional)

    if path == "tests/test_ci_plan.py":
        return impact({"routing"})
    if path.startswith(".github/workflows/"):
        return impact(FULL | {"benchmark"})
    if path == "LICENSE" or path.startswith("docs/licenses/"):
        return impact({"notices", "package"})
    if path in DOCUMENTATION or (path.startswith("docs/") and path.endswith(".md")):
        return set()
    if path == "scripts/Generate-Icon.py" or path == "src/ClipPlus/Assets/ClipPlus.svg":
        return impact({"icon"})
    if path == "src/ClipPlus.Core/ClipPlus.Core.csproj":
        return runtime_product(RELEASE, measured=True)
    if path == "src/ClipPlus.Core/ClipPayload.cs":
        return runtime_product({"core", "clipboard", "ui", "runtime", "upgrades"}, measured=True)
    if path in {"src/ClipPlus.Core/ClipStore.cs", "src/ClipPlus.Core/Preferences.cs",
                "src/ClipPlus.Core/SqlitePlatform.cs"}:
        return runtime_product({"core", "ui", "runtime", "upgrades"}, measured=True)
    if path.startswith("src/ClipPlus.Core/"):
        return runtime_product(FULL, measured=True)
    if path.startswith("src/ClipPlus/"):
        name = path.removeprefix("src/ClipPlus/")
        if name in PACKAGE_FILES:
            # Target/framework, dependencies and package identity affect the
            # executable, installer, benchmark build and embedded notices.
            return runtime_product(NATIVE | INSTALL | {"package"}, measured=True)
        if name == "ThirdPartyNotices.cs":
            return impact({"notices", "package"})
        if name in {"StartupTask.cs", "StateDirectory.cs"}:
            return runtime_product({"ui", "runtime"} | INSTALL)
        if name == "WindowsClipboard.Preservation.cs":
            return runtime_product({"clipboard", "runtime"})
        if name == "WindowsClipboard.cs" or name.startswith("WindowsClipboard."):
            return runtime_product({"clipboard", "ui", "runtime"})
        if name == "ImagePreview.cs":
            return runtime_product({"clipboard", "ui", "runtime"}, measured=True)
        if name == "ShortcutManager.cs":
            return runtime_product({"ui", "runtime"})
        if name.startswith("PopupWindow.") or name in UI_FILES:
            # UI smoke also exercises shortcut, image and native capture interaction.
            return runtime_product({"ui", "runtime"}, measured=True)
        if name.startswith("Assets/"):
            return runtime_product({"icon", "ui", "runtime"}, measured=True)
        if name == "App.xaml":
            return runtime_product({"ui", "runtime"}, measured=True)
        if name in {"App.xaml.cs", "Native.cs", "FrameworkCompatibility.cs"}:
            return runtime_product(NATIVE | INSTALL | {"runtime"}, measured=True)
        return runtime_product(FULL, measured=True)
    if path.startswith("tests/ClipPlus.Tests/"):
        return impact({"core"})
    if path.startswith("tests/ClipPlus.WindowsSmoke/"):
        name = path.removeprefix("tests/ClipPlus.WindowsSmoke/")
        if name in UI_TESTS:
            return impact({"ui"})
        if name == "Program.Clipboard.cs":
            return impact({"clipboard"})
        if name in {"Program.Preservation.cs", "Program.PreservationMedia.cs"}:
            # Installed pin tests use the native reader and OLE image fixtures.
            return impact({"clipboard", "runtime"})
        if name == "Program.Notices.cs":
            return impact({"notices"})
        if name == "Program.Benchmark.cs":
            return impact({"benchmark"})
        if name == "InstalledFlow.Preservation.cs":
            return impact({"runtime"})
        if name == "InstalledFlow.Quick.cs":
            # Also contains the independent target used by native WPF smoke.
            return impact({"runtime", "ui"})
        if name == "Program.Profiles.cs":
            return impact({"installer", "upgrades"})
        # Main dispatch, shared helpers and harness project feed every consumer.
        return impact(NATIVE | {"installer", "upgrades", "benchmark"})
    if path == "tests/Get-UpgradeFixtures.ps1":
        return impact({"upgrades", "syntax"})
    if path == "tests/Shortcut-Completion-Smoke.ps1":
        return impact({"shortcut", "syntax"})
    if path == "tests/Install-Smoke.ps1":
        return impact({"installer", "upgrades", "syntax"})
    if path == "scripts/Build-Package.ps1" or path.startswith("installer/"):
        return impact({"package", "installer", "upgrades", "syntax"})
    if path in {"scripts/ProfileAccess.cs", "scripts/Install.ps1", "scripts/Uninstall.ps1", "scripts/Invoke-Setup.ps1"}:
        return impact({"installer", "upgrades", "syntax"})
    if path in {"scripts/Setup.Common.ps1", "scripts/UserShortcut.ps1"}:
        return impact(INSTALL)
    # Unknown shared inputs may also change the measured build.
    return impact(FULL, "benchmark")


def requested_checks(paths=(), mode="pr", performance_base="", nonfunctional=()):
    if mode == "release":
        selected = set(RELEASE)
    elif mode == "performance":
        selected = {"benchmark"}
    elif mode == "pr":
        selected = set().union(*(input_checks(path) for path in paths))
    else:
        raise ValueError(f"Unknown validation mode: {mode}")
    if mode == "pr" and "src/ClipPlus/Assets/ClipPlusIcon.xaml" in nonfunctional:
        selected.add("icon")
    if performance_base:
        selected.add("benchmark")
    return selected


def plan(paths=(), mode="pr", performance_base="", reused=(), nonfunctional=()):
    selected = requested_checks(paths, mode, performance_base, nonfunctional) - (set(reused) if mode == "pr" else set())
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


def git(*args):
    return subprocess.check_output(["git", *args])


def plain_copy(value):
    return (any(c.isalpha() for c in value)
            and not any(c in "{}_" or (unicodedata.category(c).startswith("C") and c not in "\u200c\u200d") for c in value))


def xml_signature(path, source, *, preserve_display_copy=False):
    # Compare namespace bindings, processing instructions, attributes and text.
    # Do not interpret markup extensions or execute XML input.
    if "<!DOCTYPE" in source.upper():
        raise ValueError("XML document type declarations are not classified")
    prolog = re.match(r"^\s*<\?xml\s[^?]*\?>", source)
    declarations = tuple((event, item if event == "start-ns" else item.text)
                         for event, item in ET.iterparse(io.StringIO(source), events=("start-ns", "pi")))
    parser = ET.XMLParser(target=ET.TreeBuilder(insert_pis=True))
    root = ET.fromstring(source, parser=parser)
    presentation = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
    name_attr = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"
    space = "{http://www.w3.org/XML/1998/namespace}space"
    display = not preserve_display_copy and path in {"src/ClipPlus/PopupWindow.xaml", "src/ClipPlus/FloatingIconWindow.xaml"}

    def visit(node, preserve=False):
        # Never erase text/whitespace in mixed inline content or xml:space.
        preserve = (preserve or node.get(space) == "preserve"
                    or node.tag in {presentation + k for k in
                                    ("TextBlock", "Run", "Span", "Bold", "Italic", "Underline", "AccessText")})
        attrs = dict(node.attrib)
        if display:
            for key, value in attrs.items():
                if not plain_copy(value):
                    continue
                if key == "ToolTip" and isinstance(node.tag, str) and node.tag.startswith(presentation):
                    attrs[key] = "<display-copy>"
                elif key == "Text" and node.tag == presentation + "TextBlock" and "FontFamily" not in attrs:
                    attrs[key] = "<display-copy>"
                elif (key == "Content" and node.tag == presentation + "Button"
                      and node.get(name_attr) in {"ClearButton", "PinnedTab", "RecentTab"}
                      and node.get("AutomationProperties.Name")):
                    attrs[key] = "<display-copy>"
        structural = bool(len(node)) and not preserve and not (node.text or "").strip() and not any(
            (child.tail or "").strip() for child in node)
        return (node.tag, tuple(sorted(attrs.items())),
                "" if structural else node.text or "",
                tuple((visit(child, preserve), "" if structural else child.tail or "") for child in node))

    return prolog.group(0) if prolog else "", declarations, visit(root)


def python_signature(source):
    result = []
    for token in tokenize.generate_tokens(io.StringIO(source).readline):
        if token.type == tokenize.COMMENT and not re.search(
                r"^#\s*(?:!|.*coding\s*[:=]|type\s*:|noqa\b|fmt\s*:|pragma\s*:)", token.string):
            continue
        if token.type == tokenize.NL:
            continue
        result.append((token.type, token.string))
    return result


def equivalent_sources(pairs, *, preserve_display_copy=False):
    """Return only existing regular files proven to be comments/copy-only."""
    same = set()
    parsed = []
    for pair in pairs:
        path, before, after = (pair[key] for key in ("path", "before", "after"))
        if path in {"scripts/ci-plan.py", "scripts/ci-content.ps1", "tests/test_ci_plan.py"}:
            continue  # validation logic itself is checked conservatively
        try:
            if path.endswith((".xaml", ".csproj", ".props", ".xml", ".manifest", ".svg")):
                if (xml_signature(path, before, preserve_display_copy=preserve_display_copy) ==
                        xml_signature(path, after, preserve_display_copy=preserve_display_copy)):
                    same.add(path)
            elif path.endswith(".py"):
                if python_signature(before) == python_signature(after):
                    same.add(path)
            elif path.endswith((".cs", ".ps1")):
                parsed.append(pair)
        except (ValueError, SyntaxError, ET.ParseError, tokenize.TokenError) as error:
            print(f"Content comparison unavailable for {path}: {error}", file=sys.stderr)
    if parsed:
        try:
            command = ["pwsh", "-NoLogo", "-NoProfile", "-File", str(Path(__file__).resolve().with_name("ci-content.ps1"))]
            if preserve_display_copy:
                command.append("-PreserveDisplayCopy")
            output = subprocess.check_output(command, input=json.dumps(parsed).encode("utf-8"), timeout=45)
            proven = json.loads(output)
            if not isinstance(proven, list) or any(path not in {p["path"] for p in parsed} for path in proven):
                raise ValueError("unexpected content comparison result")
            same.update(proven)
        except (OSError, subprocess.SubprocessError, ValueError) as error:
            print(f"Native parser unavailable; keep affected checks: {error}", file=sys.stderr)
    return same


def effective_changes(left="HEAD^1", right="HEAD", *, preserve_display_copy=False):
    # Raw mode/blob identities prevent treating an executable-bit change,
    # symlink, deletion, addition, or rename as a display/comment edit.
    records = git("diff", "--raw", "--no-abbrev", "--no-renames", "-z", left, right).split(b"\0")
    paths, pairs = [], []
    for header, raw_path in zip(records[0:-1:2], records[1:-1:2]):
        path = os.fsdecode(raw_path)
        if not input_checks(path):
            continue
        paths.append(path)
        old_mode, new_mode, old, new, status = header.decode("ascii").lstrip(":").split()
        if status != "M" or old_mode != new_mode or old_mode not in ("100644", "100755"):
            continue
        if not path.endswith((".cs", ".ps1", ".py", ".xaml", ".csproj", ".props", ".xml", ".manifest", ".svg")):
            continue
        try:
            before, after = git("cat-file", "blob", old), git("cat-file", "blob", new)
            if before.startswith(b"\xef\xbb\xbf") != after.startswith(b"\xef\xbb\xbf"):
                continue  # Windows PowerShell's source encoding can change.
            pairs.append(dict(path=path, before=before.decode("utf-8-sig"), after=after.decode("utf-8-sig")))
        except UnicodeDecodeError:
            pass
    same = equivalent_sources(pairs, preserve_display_copy=preserve_display_copy)
    return [path for path in paths if path not in same], sorted(same)


# Evidence is reused per check, not by assuming that a green workflow ran
# every suite. Names below are the actual GitHub job/step identities.
def passed_checks(jobs):
    successful = {job["name"]: job for job in jobs if job.get("conclusion") == "success"}
    def step(job, name):
        return any(s["name"] == name and s.get("conclusion") == "success"
                   for s in successful.get(job, {}).get("steps", []))
    result = set()
    for check, name in (("routing", "Check validation routing"),
                        ("icon", "Verify generated native icon assets"),
                        ("syntax", "Validate setup script syntax"),
                        ("shortcut", "Verify shortcut helper completion observations")):
        if step("Select affected checks", name):
            result.add(check)
    if "Core tests (Windows)" in successful:
        result.add("core")
    for check in NATIVE:
        if step("Selected native Windows checks", f"Native {check} smoke"):
            result.add(check)
    if step("Selected native Windows checks", "Measure WPF performance when requested or benchmark changes"):
        result.add("benchmark")
    if (step("Build selected inputs once", "Build portable executable and graphical installer")
            or step("Selected native Windows checks", "Validate package inputs without lifecycle transfer")):
        result.add("package")
    if "Lifecycle (runtime)" in successful or "Lifecycle (candidate)" in successful:
        result.add("runtime")
    if {"Lifecycle (candidate)", "Lifecycle (fresh-faults)"} <= successful.keys():
        result.add("installer")
    if "Lifecycle (releases)" in successful:
        result.add("upgrades")
    return result


def invalidated_checks(paths, nonfunctional=()):
    impacted = set().union(*(input_checks(path, evidence=True) for path in paths))
    if "src/ClipPlus/Assets/ClipPlusIcon.xaml" in nonfunctional:
        impacted.add("icon")
    return impacted


def unaffected_checks(previous, current, requested):
    """Only an already requested benchmark needs stricter copy equivalence."""
    delta, cosmetic = effective_changes(previous, current)
    affected = invalidated_checks(delta, cosmetic)
    if ("benchmark" in requested - affected
            and any("benchmark" in input_checks(path, evidence=True) for path in cosmetic)):
        # A changed label can affect WPF measurement (text/layout), even
        # though it requires no functional test. Ordinary comments remain
        # equivalent. Only do this extra comparison for a reusable benchmark.
        strict, _ = effective_changes(previous, current, preserve_display_copy=True)
        if "benchmark" in invalidated_checks(strict):
            affected.add("benchmark")
    return requested - affected


def ancestor(base, head):
    return subprocess.run(["git", "merge-base", "--is-ancestor", base, head],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0


def same_validation_policy(previous, current):
    return subprocess.run(["git", "diff", "--quiet", previous, current, "--",
                           ".github/workflows/ci.yml", "scripts/ci-plan.py", "scripts/ci-content.ps1"],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode == 0


def eligible_run(run, pr, current_run, repo_id):
    if (run.get("id") == current_run or run.get("event") != "pull_request"
            or run.get("status") != "completed" or run.get("path") != ".github/workflows/ci.yml"
            or (run.get("head_repository") or {}).get("id") != repo_id
            or (run.get("repository") or {}).get("id") != repo_id):
        return False
    # The embedded pull_requests payload is a live PR association; GitHub
    # updates its base/head SHA even for completed historical runs.
    return any(p.get("number") == pr["number"]
               and p.get("head", {}).get("repo", {}).get("id") == repo_id
               and p.get("base", {}).get("repo", {}).get("id") == repo_id
               for p in run.get("pull_requests", []))


def recorded_context(log):
    markers = []
    for line in log.splitlines():
        match = re.fullmatch(r"\S+ CI_SCOPE_CONTEXT (.+)", line)
        if match:
            markers.append(match[1])
    if len(markers) != 1:
        return None
    try:
        return json.loads(markers[0])
    except ValueError:
        return None


def prior_context_matches(repository, jobs, expected):
    plans = [job for job in jobs if job.get("name") == "Select affected checks"
             and job.get("conclusion") == "success"]
    if len(plans) != 1:
        return False
    # Read the exact successful plan job's immutable log, not the mutable PR
    # object or a new artifact on every lightweight classification.
    log = subprocess.check_output(
        ["gh", "api", "--allow-escape-sequences",
         f"repos/{repository}/actions/jobs/{plans[0]['id']}/logs"],
        timeout=30).decode("utf-8", errors="replace")
    return recorded_context(log) == expected


def api(endpoint, *args):
    return json.loads(subprocess.check_output(["gh", "api", endpoint, *args], timeout=30))


def matching_upgrades(run_id, repository, current_snapshot):
    # Published release assets are an external mutable input. Only reuse if
    # the selected IDs and all published SHA-256 identities still match.
    try:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            if current_snapshot[0] is None:
                current = root / "current"
                subprocess.run(["pwsh", "-NoProfile", "-File", "tests/Get-UpgradeFixtures.ps1",
                                "-Repository", repository, "-FixtureDirectory", str(current),
                                "-ManifestOnly"], check=True, stdout=subprocess.DEVNULL, timeout=45)
                current_snapshot[0] = json.loads((current / "fixtures.json").read_text(encoding="utf-8-sig"))
            previous = root / "previous"
            subprocess.run(["gh", "run", "download", str(run_id), "-R", repository,
                            "-n", "ClipPlus-Upgrade-Evidence", "-D", str(previous)],
                           check=True, stdout=subprocess.DEVNULL, timeout=30)
            return json.loads((previous / "fixtures.json").read_text(encoding="utf-8-sig")) == current_snapshot[0]
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        print(f"Upgrade evidence unavailable; validate again: {error}", file=sys.stderr)
        return False


def reuse_evidence(selected):
    """Use direct successful job evidence from the same PR/base and policy."""
    if not selected or not os.environ.get("GITHUB_EVENT_PATH") or not os.environ.get("GH_TOKEN"):
        return {}
    reused = {}
    current_snapshot = [None]
    try:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
        pr = event["pull_request"]
        repository = event["repository"]["full_name"]
        repo_id = event["repository"]["id"]
        base = git("rev-parse", "HEAD^1").decode().strip()
        head = git("rev-parse", "HEAD^2").decode().strip()
        # The recorded run head equals its tested tree only if the same
        # integration base is an ancestor. Otherwise require fresh validation.
        if (pr["base"]["sha"] != base or pr["head"]["sha"] != head
                or pr["head"]["repo"]["id"] != repo_id or not ancestor(base, head)):
            return {}
        current_run = int(os.environ["GITHUB_RUN_ID"])
        tree = git("rev-parse", "HEAD^{tree}").decode().strip()
        if tree != git("rev-parse", f"{head}^{{tree}}").decode().strip():
            return {}
        context = {"repo": repo_id, "pr": pr["number"], "base": base,
                   "head": head, "tree": tree, "run": current_run,
                   "attempt": int(os.environ["GITHUB_RUN_ATTEMPT"])}
        print("CI_SCOPE_CONTEXT " + json.dumps(context, sort_keys=True), flush=True)
        # Recent history is an optional optimization; missing/older evidence
        # simply causes the corresponding check to run. No validation is lost.
        runs = api(f"repos/{repository}/actions/workflows/ci.yml/runs", "--method", "GET",
                   "-f", "event=pull_request", "-f", "status=completed",
                   "-f", f"branch={pr['head']['ref']}", "-F", "per_page=50")["workflow_runs"]
        for run in runs:
            if not eligible_run(run, pr, current_run, repo_id):
                continue
            previous = run["head_sha"]
            if not ancestor(base, previous) or not same_validation_policy(previous, "HEAD"):
                continue
            # Compare the actually tested tree, not the most recent commit's
            # message or file list. Every non-equivalent input invalidates
            # its direct and shared consumers.
            unaffected = unaffected_checks(previous, "HEAD", selected - reused.keys())
            if not unaffected:
                continue
            jobs = api(f"repos/{repository}/actions/runs/{run['id']}/attempts/{run['run_attempt']}/jobs",
                       "--method", "GET", "-F", "per_page=100")["jobs"]
            direct = [job for job in jobs if job.get("head_sha") == previous
                      and job.get("run_id") == run["id"] and job.get("run_attempt") == run["run_attempt"]]
            passed = unaffected & passed_checks(direct)
            if not passed:
                continue
            expected = dict(context, head=previous,
                            tree=git("rev-parse", f"{previous}^{{tree}}").decode().strip(),
                            run=run["id"], attempt=run["run_attempt"])
            if not prior_context_matches(repository, direct, expected):
                continue
            for check in sorted(passed):
                if check == "upgrades" and not matching_upgrades(run["id"], repository, current_snapshot):
                    continue
                reused[check] = {"run": run["id"], "head": previous, "attempt": run["run_attempt"]}
            if selected <= reused.keys():
                break
    except (OSError, KeyError, TypeError, AttributeError, ValueError, subprocess.SubprocessError) as error:
        print(f"Prior evidence unavailable; run unproven checks: {error}", file=sys.stderr)
    return reused


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=("pr", "release", "performance"), default="pr")
    parser.add_argument("--performance-base", default="")
    args = parser.parse_args()
    paths, nonfunctional = effective_changes() if args.mode == "pr" else ([], [])
    selected = requested_checks(paths, args.mode, args.performance_base, nonfunctional)
    reused = reuse_evidence(selected) if args.mode == "pr" else {}
    result = plan(paths, args.mode, args.performance_base, reused, nonfunctional)
    evidence = {"paths": paths, "nonfunctional": nonfunctional, "reused": reused, "checks": result}
    print(json.dumps(evidence, indent=2))
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8") as stream:
            stream.write("### Validation selection\n\n")
            stream.write("Changed functional inputs: " + str(len(paths)) + ".\n\n")
            if nonfunctional:
                stream.write("Proven comments/display-only: " + ", ".join(f"`{p}`" for p in nonfunctional) + ".\n\n")
            for check, proof in reused.items():
                stream.write(f"- Reused {check}: [run {proof['run']}]("
                             f"https://github.com/{os.environ['GITHUB_REPOSITORY']}/actions/runs/{proof['run']})"
                             f" (attempt {proof['attempt']}, `{proof['head']}`).\n")
            stream.write("\nOnly freshly complete qualification can publish ClipPlus-Windows.\n")
    if output := os.environ.get("GITHUB_OUTPUT"):
        with open(output, "a", encoding="utf-8") as stream:
            for name, value in result.items():
                encoded = value if isinstance(value, str) else json.dumps(value, separators=(",", ":"))
                stream.write(f"{name}={encoded}\n")


if __name__ == "__main__":
    main()
