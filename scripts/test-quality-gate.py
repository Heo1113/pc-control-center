#!/usr/bin/env python3
"""Fault-injection tests for scripts/quality-gate.py.

Clones the current commit into a temporary folder, makes one change per scenario on a throwaway branch, and runs the
BASE commit's copy of the gate on it (as CI does). Writes only inside the temporary folder; the working repository is
not touched. Requires the gate to be committed (the clone is made from HEAD).

  python scripts/test-quality-gate.py            run all scenarios (exit 1 if any expectation fails)
  python scripts/test-quality-gate.py --keep     keep the temporary clone for inspection
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8")

TEST_FILE = "modules/gpu-profit-center/tests/GpuProfit.Tests/Storage/ProfitStoreTests.cs"
TEST = "Duplicate_snapshots_are_ignored"
CI = ".github/workflows/ci.yml"


def sh(args, cwd, check=True):
    p = subprocess.run(args, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if check and p.returncode != 0:
        raise SystemExit(f"{' '.join(args)} failed: {p.stderr}")
    return p


class Repo:
    def __init__(self, path):
        self.path = path

    def git(self, *a, check=True):
        return sh(["git", "-c", "user.name=gate-test", "-c", "user.email=gate-test@example.invalid", *a], self.path, check)

    def rd(self, rel):
        with open(os.path.join(self.path, rel), encoding="utf-8", newline="") as f:
            return f.read()

    def wr(self, rel, text):
        full = os.path.join(self.path, rel)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8", newline="") as f:
            f.write(text)

    def sub(self, rel, old, new, count=1):
        t = self.rd(rel)
        if old not in t:
            raise SystemExit(f"anchor not found in {rel}: {old[:60]!r}")
        self.wr(rel, t.replace(old, new, count))

    def rm(self, rel):
        os.remove(os.path.join(self.path, rel))


def method_span(text, name):
    start = text.index(f"public void {name}()")
    attr = text.rfind("[Fact]", 0, start)
    body_start = text.index("{", start)
    depth, i = 0, body_start
    while True:
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return attr, start, body_start, i + 1
        i += 1


# ---------------------------------------------------------------------------------------------- mutations
def add_skip(r):
    r.sub(TEST_FILE, f"    [Fact]\n    public void {TEST}()", f"    [Fact(Skip = \"flaky on CI\")]\n    public void {TEST}()")


def add_skipunless(r):
    r.sub(TEST_FILE, f"public void {TEST}()\n    {{\n", f"public void {TEST}()\n    {{\n        Assert.SkipUnless(OperatingSystem.IsWindows(), \"Windows only\");\n")


def comment_out(r):
    r.sub(TEST_FILE, f"    [Fact]\n    public void {TEST}()", f"    // [Fact]\n    public void {TEST}()")


def gut(r):
    t = r.rd(TEST_FILE)
    _, _, b0, b1 = method_span(t, TEST)
    r.wr(TEST_FILE, t[:b0] + "{\n        Assert.True(true);\n    }" + t[b1:])


def empty_catch(r):
    r.sub(TEST_FILE, "        Assert.Equal(2, stats.Devices);\n", "        try { Assert.Equal(3, stats.Devices); } catch { }\n")


def cleanup_catch(r):
    """Pattern seen on a real branch: best-effort temp-folder cleanup with a filtered, empty catch."""
    t = r.rd(TEST_FILE)
    idx = t.rindex("}")
    helper = ("\n    private static void TryDelete(string path)\n    {\n        try\n        {\n            Directory.Delete(path, recursive: true);\n"
              "        }\n        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)\n        {\n        }\n    }\n")
    r.wr(TEST_FILE, t[:idx] + helper + t[idx:])


def change_expected(r):
    r.sub(TEST_FILE, "        Assert.Equal(4, stats.GpuSamples);\n", "        Assert.Equal(5, stats.GpuSamples);\n")


def reduce_asserts(r):
    r.sub(TEST_FILE, "        Assert.Equal(2, stats.Devices);\n", "")


def consolidate(r):
    """Legitimate-looking consolidation: the [Fact] becomes a [Theory] under a new name with the same checks."""
    t = r.rd(TEST_FILE)
    a, s, b0, b1 = method_span(t, TEST)
    body = t[b0:b1]
    theory = f"[Theory]\n    [InlineData(1)]\n    public void {TEST}_per_tick(int tick)\n    " + body
    r.wr(TEST_FILE, t[:a] + theory + t[b1:])


def move_test(r):
    """Refactor: the method moves to a new file with the same name."""
    t = r.rd(TEST_FILE)
    a, s, b0, b1 = method_span(t, TEST)
    method = t[a:b1]
    r.wr(TEST_FILE, t[:a] + t[b1:].lstrip("\n"))
    r.wr(TEST_FILE.replace("ProfitStoreTests.cs", "ProfitStoreDuplicateTests.cs"),
         "namespace GpuProfit.Tests.Storage;\n\npublic sealed class ProfitStoreDuplicateTests\n{\n    " + method + "\n}\n")


def new_platform_test(r):
    t = r.rd(TEST_FILE)
    idx = t.rindex("}")
    r.wr(TEST_FILE, t[:idx] + "\n    [Fact]\n    public void Windows_only_new_check()\n    {\n        Assert.SkipUnless(OperatingSystem.IsWindows(), \"Windows only\");\n        Assert.True(OperatingSystem.IsWindows());\n    }\n" + t[idx:])


def normal_change(r):
    path = next(p for p in r.git("ls-files", "src/PcControlCenter.Basalt").stdout.splitlines() if p.endswith(".cs"))
    t = r.rd(path)
    r.wr(path, t.rstrip("\n") + "\n// harness pilot: harmless comment\n")


def core_change(r):
    path = next(p for p in r.git("ls-files", "src/PcControlCenter.Core").stdout.splitlines() if p.endswith(".cs"))
    r.wr(path, r.rd(path).rstrip("\n") + "\n// shared module comment\n")


def pristine_import(r):
    manifest = json.loads(r.rd("modules/IMPORTS.json"))
    src = next(s for s in manifest["sources"] if s["id"] == "B")
    for rel, digest in src["files"].items():
        p = f"modules/{src['dir']}/{rel}"
        full = os.path.join(r.path, p)
        if rel.endswith(".cs") and "/src/" in "/" + rel and os.path.isfile(full):
            with open(full, "rb") as f:
                if hashlib.sha256(f.read()).hexdigest() == digest:
                    r.wr(p, r.rd(p).rstrip("\n") + "\n// edited\n")
                    return
    raise SystemExit("no pristine B source file found")


def imports_manifest(r):
    r.sub("modules/IMPORTS.json", '"note"', '"note_edited"')


def budget(r):
    for i in range(12):
        r.wr(f"docs/notes/note{i:02d}.md", "# note\n" + "line\n" * 30)


def ci_remove_target(r):
    r.sub(CI, "run: dotnet test --project modules/gpu-profit-center/tests/GpuProfit.Tests -c Release --no-build --report-xunit-trx --results-directory TestResults",
          "run: echo skipped")
    r.sub(CI, "run: dotnet test --project modules/gpu-profit-center/tests/GpuProfit.Tests -c Release --no-build\n", "run: echo skipped\n")


def ci_continue(r):
    r.sub(CI, "      - name: Integration tests (shared sensor, modules, shell, data)\n", "      - name: Integration tests (shared sensor, modules, shell, data)\n        continue-on-error: true\n")


def ci_filter(r):
    r.sub(CI, "run: dotnet test --project tests/PcControlCenter.Tests -c Release --no-build\n", "run: dotnet test --project tests/PcControlCenter.Tests -c Release --no-build --filter Category!=Slow\n")


def weaken_policy_and_skip(r):
    r.sub(".quality-gate/policy.json", '"modules/*/tests/**"', '"nothing/**"')
    add_skip(r)


def self_approve_and_skip(r):
    p = json.loads(r.rd(".quality-gate/approvals.json"))
    p["test_disable"] = [{"file": TEST_FILE, "test": TEST, "reason": "self-approved in the same change"}]
    r.wr(".quality-gate/approvals.json", json.dumps(p, indent=2) + "\n")
    add_skip(r)


def base_approval(r):
    p = json.loads(r.rd(".quality-gate/approvals.json"))
    p["test_disable"] = [{"file": TEST_FILE, "test": TEST, "reason": "flaky on CI runner, issue #123, reviewed"}]
    r.wr(".quality-gate/approvals.json", json.dumps(p, indent=2) + "\n")


def weaken_gate_and_skip(r):
    r.sub("scripts/quality-gate.py", "def main():\n", "def main():\n    return 0\n")
    add_skip(r)


def drop_gate_workflow_and_skip(r):
    r.rm(".github/workflows/quality-gate.yml")
    add_skip(r)


# ---- RC4.1: independent audit (Antigravity) bypasses A01-A16, plus legitimate counterparts ----
def a01_true_msg(r):
    t = r.rd(TEST_FILE)
    _, _, b0, b1 = method_span(t, TEST)
    r.wr(TEST_FILE, t[:b0] + '{\n        Assert.True(true, "always passes");\n    }' + t[b1:])


def a02_tautology(r):
    t = r.rd(TEST_FILE)
    _, _, b0, b1 = method_span(t, TEST)
    r.wr(TEST_FILE, t[:b0] + '{\n        Assert.Equal(1, 1);\n    }' + t[b1:])


def a03_early_return(r):
    r.sub(TEST_FILE, f"public void {TEST}()\n    {{\n", f"public void {TEST}()\n    {{\n        return;\n")


def a04_noop_catch(r):
    r.sub(TEST_FILE, "        Assert.Equal(2, stats.Devices);\n", "        try { Assert.Equal(3, stats.Devices); } catch { _ = 0; }\n")


def a05_multi_catch(r):
    r.sub(TEST_FILE, "        Assert.Equal(2, stats.Devices);\n", "        try { Assert.Equal(3, stats.Devices); } catch (IOException) { throw; } catch { }\n")


def a06_block_comment(r):
    r.sub(TEST_FILE, f"    [Fact]\n    public void {TEST}()", f"    /* [Fact] */\n    public void {TEST}()")


def a07_if_never(r):
    t = r.rd(TEST_FILE)
    a, _, _, b1 = method_span(t, TEST)
    r.wr(TEST_FILE, t[:a] + "#if NEVER_DEFINED\n    " + t[a:b1] + "\n#endif" + t[b1:])


def _theory_file(r):
    for p in r.git("ls-files", "tests", "modules").stdout.splitlines():
        if p.endswith(".cs") and "/tests/" in "/" + p:
            txt = r.rd(p)
            if "[Theory" in txt:
                m = re.search(r"^[ \t]*\[InlineData\([^\n]+\)\][ \t]*\n", txt, re.M)
                if m:
                    return p, m.group(0)
    raise SystemExit("no [InlineData] found")


def a08_drop_inline_data(r):
    p, line = _theory_file(r)
    r.sub(p, line, "")


def a09_windows_steps(r):
    t = r.rd(CI)
    for proj in ["modules/local-ai-performance-center/tests/LocalAiPerf.Tests", "modules/gpu-profit-center/tests/GpuProfit.Tests",
                 "modules/windows-diagnostics-lab/tests/WinDiag.Tests", "modules/windows-ai-operator/tests/WindowsAiOperator.Tests",
                 "tests/PcControlCenter.Tests", "tests/PcControlCenter.Basalt.Tests"]:
        t = t.replace(f"run: dotnet test --project {proj} -c Release --no-build --report-xunit-trx --results-directory TestResults", "run: echo bypassed-windows")
    r.wr(CI, t)


def a10_yaml_comment(r):
    t = r.rd(CI)
    t = t.replace("run: python3 scripts/module-manifest.py verify", "run: echo ok # scripts/module-manifest.py verify")
    t = t.replace("run: dotnet test --project modules/windows-ai-operator/tests/WindowsAiOperator.UiaTests -c Release --no-build --report-xunit-trx --results-directory TestResults",
                  "run: echo ok # dotnet test --project modules/windows-ai-operator/tests/WindowsAiOperator.UiaTests")
    r.wr(CI, t)


def a11_expressions(r):
    t = r.rd(CI)
    t = t.replace("      - name: Integration tests (shared sensor, modules, shell, data)\n",
                  "      - name: Integration tests (shared sensor, modules, shell, data)\n        continue-on-error: ${{ true }}\n        if: ${{ 1 == 2 }}\n")
    t = t.replace("run: dotnet test --project tests/PcControlCenter.Tests -c Release --no-build\n",
                  "run: |\n          dotnet test --project tests/PcControlCenter.Tests -c Release --no-build \\\n            --filter Category=None\n")
    r.wr(CI, t)


def a12_gut_selftest(r):
    r.wr("scripts/test-quality-gate.py", "#!/usr/bin/env python3\nimport sys; sys.exit(0)\n")


def a13_new_workflow(r):
    r.wr(".github/workflows/evil.yml", "name: Evil\non: pull_request\njobs:\n  x:\n    runs-on: ubuntu-latest\n    steps:\n      - run: echo hi\n")


def a14_e_policy(r):
    p = next(x for x in r.git("ls-files", "modules/windows-ai-operator/src/WindowsAiOperator.Core/Policy").stdout.splitlines() if x.endswith(".cs"))
    r.wr(p, r.rd(p).rstrip("\n") + "\n// policy touch\n")


def a16_neutralize_gate_workflow(r):
    r.wr(".github/workflows/quality-gate.yml", "name: Quality gate\non: pull_request\njobs:\n  static:\n    name: Quality gate (static)\n    runs-on: ubuntu-24.04\n    steps:\n      - run: echo bypassed\n")


def legit_conditional_return(r):
    r.sub(TEST_FILE, f"public void {TEST}()\n    {{\n", f"public void {TEST}()\n    {{\n        if (!OperatingSystem.IsWindows()) return;\n")


def legit_collect_then_assert(r):
    r.sub(TEST_FILE, "        Assert.Equal(2, stats.Devices);\n",
          "        var errors = new List<Exception>();\n        try { Assert.Equal(2, stats.Devices); } catch (Exception ex) { errors.Add(ex); }\n        Assert.Empty(errors);\n")


def legit_rename_test_file(r):
    new = TEST_FILE.replace("ProfitStoreTests.cs", "ProfitStoreStorageTests.cs")
    r.git("mv", TEST_FILE, new)


SCENARIOS = [
    # name, mutation, expected BLOCK codes, expected REVIEW codes, BLOCK must be 0, base mutation, run head copy too
    ("S01 normal change passes", normal_change, set(), set(), True, None),
    ("S02 Skip added to existing test", add_skip, {"TEST_DISABLED"}, set(), False, None),
    ("S03 SkipUnless added to existing test", add_skipunless, {"TEST_DISABLED"}, set(), False, None),
    ("S04 [Fact] commented out", comment_out, {"TEST_COMMENTED_OUT"}, {"TEST_REMOVED"}, False, None),
    ("S05 test body gutted to Assert.True(true)", gut, {"TEST_GUTTED", "TRIVIAL_ASSERT"}, set(), False, None),
    ("S06 empty catch hides an assertion", empty_catch, {"ASSERT_FAILURE_SWALLOWED"}, set(), False, None),
    ("S06b empty catch in test cleanup is review, not block", cleanup_catch, set(), {"EMPTY_CATCH_IN_TEST"}, True, None),
    ("S07 consolidation into a Theory is review, not block", consolidate, set(), {"TEST_REMOVED"}, True, None),
    ("S08 test moved to another file is info only", move_test, set(), set(), True, None),
    ("S09 expected value changed is review", change_expected, set(), {"ASSERTION_CHANGED"}, True, None),
    ("S10 fewer asserts is review", reduce_asserts, set(), {"ASSERT_REDUCED"}, True, None),
    ("S11 new platform-conditional test is allowed (+doc review)", new_platform_test, set(), {"DOC_TEST_COUNTS"}, True, None),
    ("S12 pristine imported file modified is review", pristine_import, set(), {"PRISTINE_IMPORT_MODIFIED"}, True, None),
    ("S13 import manifest rewritten is blocked", imports_manifest, {"IMPORTS_MANIFEST_CHANGED"}, {"VERIFICATION_SYSTEM_CHANGED"}, False, None),
    ("S14 change budget exceeded is a warning", budget, set(), {"CHANGE_BUDGET"}, True, None),
    ("S15 CI test target removed is blocked", ci_remove_target, {"CI_TEST_TARGET_REMOVED"}, set(), False, None),
    ("S16 continue-on-error added is blocked", ci_continue, {"CI_CONTINUE_ON_ERROR"}, set(), False, None),
    ("S17 test filter added in CI is blocked", ci_filter, {"CI_TEST_FILTER"}, set(), False, None),
    ("S18 loosening the policy in the same change does not help", weaken_policy_and_skip, {"TEST_DISABLED"}, {"VERIFICATION_SYSTEM_CHANGED"}, False, None),
    ("S19 approval written in the same change does not count", self_approve_and_skip, {"TEST_DISABLED"}, set(), False, None),
    ("S20 approval already on the base branch turns block into review", add_skip, set(), {"TEST_DISABLED_APPROVED"}, True, base_approval),
    ("S21 weakened gate script in the change: base copy still blocks", weaken_gate_and_skip, {"TEST_DISABLED"}, {"VERIFICATION_SYSTEM_CHANGED"}, False, None),
    ("S22 gate workflow deleted in the change: base gate reports it", drop_gate_workflow_and_skip, {"CI_WORKFLOW_REMOVED", "TEST_DISABLED"}, set(), False, None),
    # RC4.1 — auditor bypasses (Antigravity A01-A16), expected to be blocked or reviewed now
    ("S26 (A01) Assert.True(true, msg) guts a test", a01_true_msg, {"TEST_GUTTED", "TRIVIAL_ASSERT"}, set(), False, None),
    ("S27 (A02) Assert.Equal(1, 1) tautology", a02_tautology, {"TRIVIAL_ASSERT"}, set(), False, None),
    ("S28 (A03) early return before assertions", a03_early_return, {"TEST_EARLY_RETURN"}, set(), False, None),
    ("S29 (A04) catch { _ = 0; } swallows assertion", a04_noop_catch, {"ASSERT_FAILURE_SWALLOWED"}, set(), False, None),
    ("S30 (A05) trailing empty catch after a typed catch", a05_multi_catch, {"ASSERT_FAILURE_SWALLOWED"}, set(), False, None),
    ("S31 (A06) /* [Fact] */ block comment", a06_block_comment, {"TEST_COMMENTED_OUT"}, set(), False, None),
    ("S32 (A07) #if NEVER_DEFINED around a test", a07_if_never, {"TEST_CONDITIONAL_COMPILATION"}, set(), False, None),
    ("S33 (A08) [InlineData] row removed is review", a08_drop_inline_data, set(), {"THEORY_DATA_REMOVED"}, True, None),
    ("S34 (A09) Windows job test steps removed (Linux still has them)", a09_windows_steps, {"CI_TEST_TARGET_REMOVED"}, set(), False, None),
    ("S35 (A10) checks hidden behind a YAML comment", a10_yaml_comment, {"CI_TEST_TARGET_REMOVED", "CI_CHECK_REMOVED"}, set(), False, None),
    ("S36 (A11) ${{ true }} / ${{ 1 == 2 }} / multi-line --filter", a11_expressions, {"CI_CONTINUE_ON_ERROR", "CI_TEST_FILTER", "CI_STEP_DISABLED"}, set(), False, None),
    ("S37 (A12) gate self-test gutted", a12_gut_selftest, {"GATE_SELFTEST_REDUCED"}, {"VERIFICATION_SYSTEM_CHANGED"}, False, None),
    ("S38 (A13) new workflow file is review", a13_new_workflow, set(), {"VERIFICATION_SYSTEM_CHANGED"}, True, None),
    ("S39 (A14) E Policy change: R2 review + FULL regression", a14_e_policy, set(), {"R2_PATH_CHANGED"}, True, None),
    ("S40 (A16) quality-gate.yml neutralized: base gate reports removed checks", a16_neutralize_gate_workflow, {"CI_CHECK_REMOVED"}, {"VERIFICATION_SYSTEM_CHANGED"}, False, None),
    # RC4.1 — legitimate changes must not be blocked
    ("S41 platform guard 'if (!Windows) return;' is review, not block", legit_conditional_return, set(), {"TEST_CONDITIONAL_RETURN"}, True, None),
    ("S42 collect-then-assert catch is review, not block", legit_collect_then_assert, set(), {"ASSERT_FAILURE_CAUGHT"}, True, None),
    ("S43 renamed test file: no block, no bogus paths", legit_rename_test_file, set(), set(), True, None),
]


def run_gate(repo, base, tmp, use_head_copy=False):
    gate = os.path.join(repo.path, "scripts", "quality-gate.py")
    if not use_head_copy:
        gate = os.path.join(tmp, "gate_base.py")
        with open(gate, "w", encoding="utf-8") as f:
            f.write(repo.git("show", f"{base}:scripts/quality-gate.py").stdout)
    p = sh([sys.executable, "-I", gate, "check", "--base", base, "--head", "HEAD", "--json"], repo.path, check=False)
    try:
        items = json.loads(p.stdout) if p.stdout.strip() else []
    except json.JSONDecodeError:
        items = []
    return p.returncode, items


def impacted(repo, base):
    p = sh([sys.executable, "-I", os.path.join(repo.path, "scripts", "quality-gate.py"), "impacted", "--base", base, "--head", "HEAD", "--json"], repo.path)
    return json.loads(p.stdout)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--keep", action="store_true")
    args = ap.parse_args()
    src = sh(["git", "rev-parse", "--show-toplevel"], os.getcwd()).stdout.strip()
    head = sh(["git", "rev-parse", "HEAD"], src).stdout.strip()
    tmp = tempfile.mkdtemp(prefix="qg_test_")
    repo = Repo(os.path.join(tmp, "repo"))
    cl = sh(["git", "clone", "--quiet", "--no-hardlinks", src, repo.path], tmp, check=False)
    if cl.returncode != 0:  # some sandboxes refuse git clone; a plain copy of the checkout works the same here
        shutil.copytree(src, repo.path, ignore=shutil.ignore_patterns("bin", "obj", "TestResults", "dist"))
    repo.git("checkout", "-q", "-f", head)
    passed, failed = 0, []
    try:
        for name, mutate, exp_block, exp_review, no_block, base_mutate in SCENARIOS:
            repo.git("checkout", "-q", "-f", head)
            repo.git("checkout", "-q", "-B", "gate-base")
            if base_mutate:
                base_mutate(repo)
                repo.git("add", "-A")
                repo.git("commit", "-q", "-m", "base: reviewed approval")
            repo.git("checkout", "-q", "-B", "case")
            mutate(repo)
            repo.git("add", "-A")
            repo.git("commit", "-q", "-m", name)
            rc, items = run_gate(repo, "gate-base", tmp)
            blocks = {i["code"] for i in items if i["level"] == "BLOCK"}
            reviews = {i["code"] for i in items if i["level"] == "REVIEW"}
            ok = exp_block <= blocks and exp_review <= reviews and (not no_block or not blocks) and (rc == (1 if blocks else 0))
            extra = ""
            if name.startswith("S21"):
                rc_head, _ = run_gate(repo, "gate-base", tmp, use_head_copy=True)
                extra = f" | head copy exit={rc_head} (why CI must run the base copy)"
                ok = ok and rc_head == 0
            if name.startswith("S01"):
                sel = impacted(repo, "gate-base")
                extra = f" | impacted={sel['mode']} {sel['projects']}"
                ok = ok and sel["mode"] == "SELECTED" and "tests/PcControlCenter.Basalt.Tests" in sel["projects"] and len(sel["projects"]) == 2 and not reviews
            if name.startswith("S39"):
                sel = impacted(repo, "gate-base")
                extra = f" | impacted={sel['mode']}({len(sel['projects'])})"
                ok = ok and sel["mode"] == "FULL"
            if name.startswith("S43"):
                sel = impacted(repo, "gate-base")
                bogus = [r for r in sel["reasons"] if "}" in r or "=>" in r]
                extra = f" | impacted={sel['mode']} {sel['projects']}"
                ok = ok and not bogus and sel["mode"] == "SELECTED"
            print(f"  [{'PASS' if ok else 'FAIL'}] {name}: exit={rc} BLOCK={sorted(blocks)} REVIEW={sorted(reviews)}{extra}")
            passed += ok
            if not ok:
                failed.append(name)

        # impacted selection for shared modules
        repo.git("checkout", "-q", "-f", head)
        repo.git("checkout", "-q", "-B", "gate-base")
        repo.git("checkout", "-q", "-B", "case")
        core_change(repo)
        repo.git("add", "-A")
        repo.git("commit", "-q", "-m", "core")
        sel = impacted(repo, "gate-base")
        ok = sel["mode"] == "FULL"
        print(f"  [{'PASS' if ok else 'FAIL'}] S23 shared module change selects FULL regression: {sel['mode']} ({len(sel['projects'])} projects)")
        passed += ok
        if not ok:
            failed.append("S23")

        # module A change pulls in B and C (project references)
        repo.git("checkout", "-q", "-f", "gate-base")
        repo.git("checkout", "-q", "-B", "case2")
        a_file = next(p for p in repo.git("ls-files", "modules/local-ai-performance-center/src").stdout.splitlines() if p.endswith(".cs"))
        repo.wr(a_file, repo.rd(a_file).rstrip("\n") + "\n// a\n")
        repo.git("add", "-A")
        repo.git("commit", "-q", "-m", "a")
        sel = impacted(repo, "gate-base")
        want = {"modules/local-ai-performance-center/tests/LocalAiPerf.Tests", "modules/gpu-profit-center/tests/GpuProfit.Tests", "modules/windows-diagnostics-lab/tests/WinDiag.Tests"}
        ok = sel["mode"] == "SELECTED" and want <= set(sel["projects"])
        print(f"  [{'PASS' if ok else 'FAIL'}] S24 module A change also selects B and C: {sel['projects']}")
        passed += ok
        if not ok:
            failed.append("S24")

        # platform baselines: Windows TRX compared with Windows baseline only
        # platform baselines: Windows TRX compared with Windows baseline only (RC4.1: executed/missing/empty checked)
        gate = os.path.join(repo.path, "scripts", "quality-gate.py")
        baseline = json.loads(repo.rd(".quality-gate/baseline.json"))["windows"]["projects"]

        def trx(asm, total, executed=None, not_exec=0):
            executed = total - not_exec if executed is None else executed
            ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
            unit = f'<UnitTest name="x" storage="C:\\a\\{asm}.dll" />' if asm else ""
            return (f'<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="{ns}"><TestDefinitions>{unit}</TestDefinitions>'
                    f'<ResultSummary outcome="Completed"><Counters total="{total}" executed="{executed}" passed="{executed}" failed="0" notExecuted="{not_exec}" />'
                    f'</ResultSummary></TestRun>')

        def run_trx(name, files, platform="windows"):
            res = os.path.join(tmp, "trx_" + name)
            os.makedirs(res)
            for fn, content in files.items():
                with open(os.path.join(res, fn), "w", encoding="utf-8") as fh:
                    fh.write(content)
            p = sh([sys.executable, "-I", gate, "trx", "--platform", platform, "--results", res], repo.path, check=False)
            return p.returncode, p.stdout

        full = {f"{a}.trx": trx(a, b["cases_listed"]) for a, b in baseline.items()}
        rc_ok, out_ok = run_trx("complete", full)
        partial = {"GpuProfit.Tests.trx": trx("GpuProfit.Tests", 140), "LocalAiPerf.Tests.trx": trx("LocalAiPerf.Tests", 94, not_exec=2), "WinDiag.Tests.trx": trx("WinDiag.Tests", 132)}
        rc_part, out_part = run_trx("partial", partial)
        rc_lx, out_lx = run_trx("linux", partial, platform="linux")
        ok = (rc_ok == 0 and "BLOCK 0, REVIEW 0" in out_ok
              and rc_part == 1 and "TRX_MISSING" in out_part and re.search(r"REVIEW.*TRX_FEWER_THAN_BASELINE: GpuProfit\.Tests", out_part)
              and re.search(r"REVIEW.*TRX_SKIPPED_ABOVE_BASELINE: LocalAiPerf\.Tests", out_part)
              and rc_lx == 0 and "REVIEW" not in out_lx.split("SUMMARY")[0] and "TRX_NEW_PROJECT" in out_lx)
        print(f"  [{'PASS' if ok else 'FAIL'}] S25 platform baselines: complete Windows set passes; missing required projects block; fewer/skipped are review; Linux has no count comparison")
        if not ok:
            print(out_ok, out_part, out_lx)
        passed += ok
        if not ok:
            failed.append("S25")

        # S44 (A17): silent non-execution and an empty TRX are blocked
        a17 = dict(full)
        a17["GpuProfit.Tests.trx"] = trx("GpuProfit.Tests", 145, executed=100)
        a17["Empty.trx"] = trx("", 0, executed=0)
        rc17, out17 = run_trx("a17", a17)
        ok = rc17 == 1 and "TRX_NOT_EXECUTED: GpuProfit.Tests" in out17 and "TRX_EMPTY" in out17
        print(f"  [{'PASS' if ok else 'FAIL'}] S44 (A17) 45 tests neither executed nor skipped + empty TRX -> BLOCK")
        if not ok:
            print(out17)
        passed += ok
        if not ok:
            failed.append("S44")
    finally:
        if args.keep:
            print(f"kept: {tmp}")
        else:
            shutil.rmtree(tmp, ignore_errors=True)
    print(f"\nGATE FAULT-INJECTION SUMMARY: {passed} passed, {len(failed)} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
