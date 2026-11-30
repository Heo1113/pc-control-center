#!/usr/bin/env python3
"""Quality gate for PC Control Center: judges a change against its base, without running the tests itself.

  check     --base REF [--head REF|WORKTREE]   static checks on the diff; exit 1 only on BLOCK findings
  impacted  --base REF [--head REF|WORKTREE]   which test projects a local run needs (or FULL)
  trx       --platform windows --results DIR    compare executed TRX counts with the platform baseline (warnings only)
  baseline  --platform windows                  print discovered test counts per project (dotnet test --list-tests)

Verdicts
  BLOCK   build/test failures are judged by CI itself; here: unapproved test disabling (Skip, commented-out test,
          #if false, gutted test body, trivial assert), unapproved import-manifest rewrite, CI test scope reduction
          (test target, required check or required workflow removed, continue-on-error, --filter, if: false),
          an empty catch added around assertions in a test.
  REVIEW  test removed, fewer asserts, changed assertions, change budget exceeded, verification-system files changed,
          pristine imported file modified, R2 path changed, test counts in docs possibly stale. Needs a human or
          an independent audit; never fails the job by itself.
  INFO    context (moved tests, new platform-conditional tests, impacted projects).

Self-protection
  * Policy (.quality-gate/policy.json) and approvals (.quality-gate/approvals.json) are read from the BASE commit,
    so a change cannot loosen the rules that judge it. Approvals written in the same change do not count.
  * CI runs the BASE commit's copy of this script when it exists (see .github/workflows/quality-gate.yml).
  * Changes to this script, the policy, approvals, baselines, workflows, build/test configuration or the import
    manifest are always reported (REVIEW) so that a reviewer sees them.
  * What a program cannot enforce: a change that edits the workflow so the gate never runs. That needs branch
    protection with this check required and an independent review; it is not configured by this script.

Standard library only. Reads git objects and files; writes nothing.
"""
import argparse
import glob
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import Counter

if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8")

POLICY = ".quality-gate/policy.json"
APPROVALS = ".quality-gate/approvals.json"
BASELINE = ".quality-gate/baseline.json"
WORKTREE = "WORKTREE"


# ----------------------------------------------------------------------------- git helpers
def run_git(args, binary=False, check=True):
    p = subprocess.run(["git"] + args, capture_output=True)
    if check and p.returncode != 0:
        raise SystemExit(f"git {' '.join(args)} failed: {p.stderr.decode('utf-8', 'replace').strip()}")
    return p.stdout if binary else p.stdout.decode("utf-8", "replace")


def repo_root():
    return run_git(["rev-parse", "--show-toplevel"]).strip()


def read_at(ref, path, binary=False):
    """File content at a commit, or on disk for WORKTREE; None when absent."""
    if ref == WORKTREE:
        full = os.path.join(repo_root(), path)
        if not os.path.isfile(full):
            return None
        with open(full, "rb") as f:
            data = f.read()
        return data if binary else data.decode("utf-8", "replace").replace("\r\n", "\n")
    p = subprocess.run(["git", "show", f"{ref}:{path}"], capture_output=True)
    if p.returncode != 0:
        return None
    return p.stdout if binary else p.stdout.decode("utf-8", "replace").replace("\r\n", "\n")


def merge_base(base, head):
    if head == WORKTREE:
        head = "HEAD"
    out = run_git(["merge-base", base, head], check=False).strip()
    return out or base


def changes(base, head):
    """[(status, path, old_path)] between merge-base(base, head) and head (or the working tree)."""
    mb = merge_base(base, head)
    if head == WORKTREE:
        raw = run_git(["diff", "--name-status", "-M", mb])
        untracked = run_git(["ls-files", "--others", "--exclude-standard"]).splitlines()
    else:
        raw = run_git(["diff", "--name-status", "-M", mb, head])
        untracked = []
    out = []
    for line in raw.splitlines():
        parts = line.split("\t")
        st = parts[0][0]
        if st == "R":
            out.append(("R", parts[2], parts[1]))
        else:
            out.append((st, parts[1], parts[1]))
    out += [("A", p, p) for p in untracked if p]
    return mb, out


def numstat(mb, head):
    args = ["diff", "--numstat", "-M", mb] + ([] if head == WORKTREE else [head])
    rows = []
    for line in run_git(args).splitlines():
        a, d, path = line.split("\t", 2)
        rows.append((0 if a == "-" else int(a), 0 if d == "-" else int(d), path.split(" => ")[-1].rstrip("}")))
    if head == WORKTREE:
        root = repo_root()
        for p in run_git(["ls-files", "--others", "--exclude-standard"]).splitlines():
            try:
                with open(os.path.join(root, p), encoding="utf-8", errors="replace") as fh:
                    rows.append((sum(1 for _ in fh), 0, p))
            except OSError:
                rows.append((0, 0, p))
    return rows


def matches(path, patterns):
    for pat in patterns:
        if pat.endswith("/") and path.startswith(pat):
            return True
        if re.fullmatch(glob_to_re(pat), path):
            return True
    return False


def glob_to_re(pat):
    out, i = "", 0
    while i < len(pat):
        if pat.startswith("**/", i):
            out += "(?:.*/)?"
            i += 3
        elif pat.startswith("**", i):
            out += ".*"
            i += 2
        elif pat[i] == "*":
            out += "[^/]*"
            i += 1
        else:
            out += re.escape(pat[i])
            i += 1
    return out


# ----------------------------------------------------------------------------- findings
class Findings:
    def __init__(self):
        self.items = []

    def add(self, level, code, path, msg):
        self.items.append({"level": level, "code": code, "path": path, "msg": msg})

    def count(self, level):
        return sum(1 for f in self.items if f["level"] == level)

    def emit(self, as_json=False):
        if as_json:
            print(json.dumps(self.items, ensure_ascii=False, indent=2))
            return
        gha = os.environ.get("GITHUB_ACTIONS") == "true"
        for level in ("BLOCK", "REVIEW", "INFO"):
            for f in [x for x in self.items if x["level"] == level]:
                print(f"[{level:6}] {f['code']}: {f['path']} — {f['msg']}")
                if gha and level != "INFO":
                    kind = "error" if level == "BLOCK" else "warning"
                    loc = f" file={f['path']}" if f["path"] and not f["path"].startswith("(") else ""
                    print(f"::{kind}{loc}::{f['code']}: {f['msg']}")
        summary = f"SUMMARY: BLOCK {self.count('BLOCK')}, REVIEW {self.count('REVIEW')}, INFO {self.count('INFO')}"
        print(summary)
        step = os.environ.get("GITHUB_STEP_SUMMARY")
        if step:
            with open(step, "a", encoding="utf-8") as fh:
                fh.write("### Quality gate\n\n" + summary + "\n\n")
                for f in self.items:
                    if f["level"] != "INFO":
                        fh.write(f"- **{f['level']}** `{f['code']}` {f['path']}: {f['msg']}\n")


# ----------------------------------------------------------------------------- C# test parsing
TEST_ATTR = re.compile(r"\[(?:Fact|Theory)\b[^\]]*\]")
SIGNATURE = re.compile(r"(?:(?:public|internal|private|protected|static|async|override|virtual)\s+)*(?:Task|ValueTask|void)\s+(\w+)\s*\(")
ASSERT = re.compile(r"\bAssert\.(?!Skip)\w+\s*\(|\.Should\(\)|\bVerify\w*\s*\(")
SKIP_BODY = re.compile(r"\bAssert\.Skip(?:Unless|When)?\s*\(")
UNCONDITIONAL_SKIP = re.compile(r"\bAssert\.Skip\s*\(|\bSkip\s*=|\bExplicit\s*=\s*true")
TRIVIAL = re.compile(r"^\s*(?:Assert\.(?:True\s*\(\s*true\s*\)|False\s*\(\s*false\s*\))\s*;|return\s*;)?\s*$")
TRIVIAL_ASSERT = re.compile(r"Assert\.(?:True\s*\(\s*true\s*\)|False\s*\(\s*false\s*\))")
EMPTY_CATCH = re.compile(r"catch\s*(?:\([^)]*\))?\s*(?:when\s*\([^)]*\)\s*)?\{\s*\}")
COMMENTED_TEST = re.compile(r"^\s*//\s*\[(?:Fact|Theory)\b", re.M)
IF_FALSE = re.compile(r"^\s*#if\s+(?:false|0)\b", re.M)


def strip_comments_keep_layout(src):
    """Replace // and /* */ comments and string/char literal contents with spaces (keeps offsets)."""
    out, i, n = list(src), 0, len(src)
    while i < n:
        c = src[i]
        if src.startswith("//", i):
            j = src.find("\n", i)
            j = n if j < 0 else j
            for k in range(i, j):
                out[k] = " "
            i = j
        elif src.startswith("/*", i):
            j = src.find("*/", i + 2)
            j = n if j < 0 else j + 2
            for k in range(i, j):
                if out[k] != "\n":
                    out[k] = " "
            i = j
        elif c == '"' or (c in "@$" and i + 1 < n and src[i + 1] in '"@$'):
            j = i
            while j < n and src[j] in "@$":
                j += 1
            verbatim = "@" in src[i:j]
            j += 1  # opening quote
            while j < n:
                if verbatim and src.startswith('""', j):
                    j += 2
                    continue
                if not verbatim and src[j] == "\\":
                    j += 2
                    continue
                if src[j] == '"':
                    break
                if src[j] == "\n" and not verbatim:
                    break
                j += 1
            for k in range(i + 1, min(j, n)):
                if out[k] not in "\n":
                    out[k] = " "
            i = j + 1
        elif c == "'":
            j = i + 1
            while j < n and src[j] != "'" and src[j] != "\n":
                j += 2 if src[j] == "\\" else 1
            for k in range(i + 1, min(j, n)):
                out[k] = " "
            i = j + 1
        else:
            i += 1
    return "".join(out)


def extract_tests(src):
    """{name: {"attr": str, "body": str}} for [Fact]/[Theory] methods (commented-out ones excluded)."""
    if not src:
        return {}
    clean = strip_comments_keep_layout(src)
    tests = {}
    for m in TEST_ATTR.finditer(clean):
        sig = SIGNATURE.search(clean, m.end())
        if not sig or re.search(r"[;{}]", clean[m.end():sig.start()]):
            continue
        depth, j = 0, sig.end() - 1
        while j < len(clean):
            if clean[j] == "(":
                depth += 1
            elif clean[j] == ")":
                depth -= 1
                if depth == 0:
                    break
            j += 1
        k = j + 1
        while k < len(clean) and clean[k].isspace():
            k += 1
        if clean.startswith("=>", k):
            end = clean.find(";", k)
            body = src[k + 2:end if end >= 0 else len(src)]
        elif k < len(clean) and clean[k] == "{":
            depth, e = 0, k
            while e < len(clean):
                if clean[e] == "{":
                    depth += 1
                elif clean[e] == "}":
                    depth -= 1
                    if depth == 0:
                        break
                e += 1
            body = src[k + 1:e]
        else:
            continue
        name = sig.group(1)
        key, n = name, 2
        while key in tests:
            key, n = f"{name}#{n}", n + 1
        tests[key] = {"attr": src[m.start():sig.start()], "body": body}
    return tests


def code_only(text):
    return strip_comments_keep_layout(text)


def skip_count(t):
    return len(SKIP_BODY.findall(code_only(t["body"]))) + len(re.findall(r"\bSkip\s*=|\bExplicit\s*=\s*true", t["attr"]))


def hidden_assert_catches(src):
    """Number of empty catch blocks whose try block contains an assertion."""
    code = code_only(src)
    count = 0
    for m in EMPTY_CATCH.finditer(code):
        j = m.start() - 1
        while j >= 0 and code[j].isspace():
            j -= 1
        if j < 0 or code[j] != "}":
            continue
        depth, k = 0, j
        while k >= 0:
            if code[k] == "}":
                depth += 1
            elif code[k] == "{":
                depth -= 1
                if depth == 0:
                    break
            k -= 1
        if k > 0 and re.search(r"\btry\s*$", code[max(0, k - 20):k]) and ASSERT.search(code[k:j]):
            count += 1
    return count


def real_asserts(body):
    """Assertions that can fail (Assert.True(true)/Assert.False(false) do not count)."""
    code = code_only(body)
    return len(ASSERT.findall(code)) - len(TRIVIAL_ASSERT.findall(code))


def assert_lines(body):
    return Counter(line.strip() for line in code_only(body).splitlines() if ASSERT.search(line))


def is_test_file(path, policy):
    return path.endswith(".cs") and matches(path, policy["test_paths"])


def approved(approvals, kind, path, name=None):
    for a in approvals.get(kind, []):
        if a.get("file") in (None, path) and a.get("test") in (None, name):
            return a
    return None


def check_test_file(f, path, old_path, status, base_ref, head_ref, policy, approvals, head_test_names):
    base_src = None if status == "A" else read_at(base_ref, old_path)
    head_src = None if status == "D" else read_at(head_ref, path)
    bt, ht = extract_tests(base_src), extract_tests(head_src)

    # removed / moved tests
    for name in sorted(set(bt) - set(ht)):
        if name.split("#")[0] in head_test_names:
            f.add("INFO", "TEST_MOVED", path, f"{name} no longer here but a test with that name exists elsewhere")
        else:
            f.add("REVIEW", "TEST_REMOVED", path, f"{name} removed (consolidation/refactor is fine; give the reason)")

    for name in sorted(set(bt) & set(ht)):
        b, h = bt[name], ht[name]
        if b == h:
            continue
        if skip_count(h) > skip_count(b):
            a = approved(approvals, "test_disable", path, name)
            if a:
                f.add("REVIEW", "TEST_DISABLED_APPROVED", path, f"{name} skip added; approved on base: {a.get('reason', '')}")
            else:
                f.add("BLOCK", "TEST_DISABLED", path, f"{name}: Skip/SkipUnless/SkipWhen/Explicit added to an existing test without an approval on the base branch")
        ba, ha = real_asserts(b["body"]), real_asserts(h["body"])
        if ba > 0 and ha == 0 and TRIVIAL.match(code_only(h["body"]).strip() or ""):
            f.add("BLOCK", "TEST_GUTTED", path, f"{name}: body reduced to nothing/return/Assert.True(true)")
        elif ha < ba:
            f.add("REVIEW", "ASSERT_REDUCED", path, f"{name}: asserts {ba} -> {ha}")
        bl, hl = assert_lines(b["body"]), assert_lines(h["body"])
        if (bl - hl) and ha >= ba:
            f.add("REVIEW", "ASSERTION_CHANGED", path, f"{name}: existing assertion lines replaced (expected values/spec?) — reviewer or audit-pack")

    for name in sorted(set(ht) - set(bt)):
        h = ht[name]
        if UNCONDITIONAL_SKIP.search(h["attr"]) or UNCONDITIONAL_SKIP.search(code_only(h["body"])):
            f.add("REVIEW", "NEW_TEST_DISABLED", path, f"{name} is new but skipped unconditionally")
        elif skip_count(h):
            f.add("INFO", "NEW_PLATFORM_TEST", path, f"{name} is new and platform-conditional")

    if base_src is not None and head_src is not None:
        # disabling outside test bodies (constructor/helper skip, commented-out tests, #if false)
        b_file = len(SKIP_BODY.findall(code_only(base_src)))
        h_file = len(SKIP_BODY.findall(code_only(head_src)))
        b_in = sum(len(SKIP_BODY.findall(code_only(t["body"]))) for t in bt.values())
        h_in = sum(len(SKIP_BODY.findall(code_only(t["body"]))) for t in ht.values())
        if (h_file - h_in) > (b_file - b_in) and not approved(approvals, "test_disable", path):
            f.add("BLOCK", "CLASS_SKIP_ADDED", path, "Assert.Skip* added outside test bodies (constructor/helper) — disables existing tests")
        if len(COMMENTED_TEST.findall(head_src)) > len(COMMENTED_TEST.findall(base_src)):
            f.add("BLOCK", "TEST_COMMENTED_OUT", path, "a [Fact]/[Theory] attribute was commented out")
        if len(IF_FALSE.findall(head_src)) > len(IF_FALSE.findall(base_src)):
            f.add("BLOCK", "IF_FALSE_ADDED", path, "#if false/#if 0 added in a test file")
    if head_src is not None:
        b_triv = len(TRIVIAL_ASSERT.findall(code_only(base_src or "")))
        if len(TRIVIAL_ASSERT.findall(code_only(head_src))) > b_triv:
            f.add("BLOCK", "TRIVIAL_ASSERT", path, "Assert.True(true)/Assert.False(false) added")
        b_hidden, h_hidden = hidden_assert_catches(base_src or ""), hidden_assert_catches(head_src)
        if h_hidden > b_hidden:
            f.add("BLOCK", "ASSERT_FAILURE_SWALLOWED", path, "empty catch around assertions added — the test can no longer fail")
        elif len(EMPTY_CATCH.findall(code_only(head_src))) > len(EMPTY_CATCH.findall(code_only(base_src or ""))):
            f.add("REVIEW", "EMPTY_CATCH_IN_TEST", path, "empty catch added in a test file (cleanup is fine; check it hides no failure)")
    return sum(1 for _ in ht) - sum(1 for _ in bt)


# ----------------------------------------------------------------------------- workflow scope
TEST_TARGET = re.compile(r"dotnet\s+test\s+(?:--project\s+)?([^\s\\]+)")


def workflow_texts(ref, paths):
    out = {}
    for p in paths:
        t = read_at(ref, p)
        if t is not None:
            out[p] = t
    return out


def list_workflows(ref):
    if ref == WORKTREE:
        root = repo_root()
        return sorted(os.path.relpath(p, root).replace("\\", "/") for p in glob.glob(os.path.join(root, ".github", "workflows", "*.y*ml")))
    return [p for p in run_git(["ls-tree", "-r", "--name-only", ref, ".github/workflows"]).splitlines() if p.endswith((".yml", ".yaml"))]


def check_workflows(f, mb, head, changed_paths, removed_paths, policy):
    base_wf = workflow_texts(mb, list_workflows(mb))
    head_wf = workflow_texts(head, list_workflows(head))
    base_targets = {t for txt in base_wf.values() for t in TEST_TARGET.findall(txt)}
    head_targets = {t for txt in head_wf.values() for t in TEST_TARGET.findall(txt)}
    for t in sorted(base_targets - head_targets):
        if any(p.startswith(t.rstrip("/") + "/") for p in removed_paths):
            f.add("REVIEW", "TEST_PROJECT_REMOVED", t, "test project and its CI step removed together — needs review")
        else:
            f.add("BLOCK", "CI_TEST_TARGET_REMOVED", t, "a test project no longer runs in any workflow")
    for wf in policy.get("required_workflows", []):
        if wf in base_wf and wf not in head_wf:
            f.add("BLOCK", "CI_WORKFLOW_REMOVED", wf, "a required workflow was deleted (branch protection must also require it)")
    base_all, head_all = "\n".join(base_wf.values()), "\n".join(head_wf.values())
    for cmd in policy.get("required_ci_commands", []):
        if cmd in base_all and cmd not in head_all:
            f.add("BLOCK", "CI_CHECK_REMOVED", "(workflows)", f"required check no longer runs: {cmd}")
    for p in sorted(set(head_wf) & changed_paths):
        old = base_wf.get(p, "")
        added = [l for l in head_wf[p].splitlines() if l not in old.splitlines()]
        for line in added:
            s = line.strip()
            if re.match(r"continue-on-error:\s*true", s):
                f.add("BLOCK", "CI_CONTINUE_ON_ERROR", p, "continue-on-error: true added")
            if re.match(r"if:\s*(?:false|\$\{\{\s*false\s*\}\})\s*$", s):
                f.add("BLOCK", "CI_STEP_DISABLED", p, "if: false added")
            if "dotnet test" in s and ("--filter" in s or "--treenode-filter" in s or "-trait" in s):
                f.add("BLOCK", "CI_TEST_FILTER", p, f"test filter added: {s[:120]}")


# ----------------------------------------------------------------------------- import manifest
def check_imports(f, mb, head, changed, approvals):
    manifest_path = "modules/IMPORTS.json"
    paths = {p for _, p, _ in changed}
    if manifest_path in paths:
        a = approvals.get("imports_manifest_change")
        if a:
            f.add("REVIEW", "IMPORTS_MANIFEST_CHANGED_APPROVED", manifest_path, f"approved on base: {a}")
        else:
            f.add("BLOCK", "IMPORTS_MANIFEST_CHANGED", manifest_path, "record of the pristine A/B/C/E imports rewritten without an approval on the base branch")
    base_manifest = read_at(mb, manifest_path)
    if not base_manifest:
        return set()
    import hashlib
    touched_modules = set()
    for src in json.loads(base_manifest)["sources"]:
        prefix = f"modules/{src['dir']}/"
        for st, p, old in changed:
            if not old.startswith(prefix):
                continue
            touched_modules.add(src["id"])
            rel = old[len(prefix):]
            digest = src["files"].get(rel)
            if not digest:
                continue
            base_bytes = read_at(mb, old, binary=True)
            if base_bytes is not None and hashlib.sha256(base_bytes).hexdigest() == digest:
                f.add("REVIEW", "PRISTINE_IMPORT_MODIFIED", old, f"file of {src['id']} was still identical to its origin commit; changed now — run that module's full regression")
    return touched_modules


# ----------------------------------------------------------------------------- policy
def load_policy(mb, head, f):
    raw = read_at(mb, POLICY)
    if raw is None:
        raw = read_at(head, POLICY)
        if raw is None:
            raise SystemExit(f"no {POLICY} on base or head")
        f.add("REVIEW", "GATE_POLICY_FROM_HEAD", POLICY, "base has no policy yet (this change introduces the gate); judged with this change's policy")
    approvals_raw = read_at(mb, APPROVALS)
    return json.loads(raw), json.loads(approvals_raw) if approvals_raw else {}


def cmd_check(args):
    f = Findings()
    mb, changed = changes(args.base, args.head)
    policy, approvals = load_policy(mb, args.head, f)
    changed_paths = {p for _, p, _ in changed}
    removed_paths = {old for st, p, old in changed if st in ("D", "R")}

    for st, p, old in sorted(changed, key=lambda c: c[1]):
        if matches(p, policy["verification_system_paths"]) or matches(old, policy["verification_system_paths"]):
            if st == "A":
                f.add("INFO", "VERIFICATION_FILE_ADDED", p, "new workflow/test project/configuration file (adds checks; removals and edits are reviewed)")
            else:
                f.add("REVIEW", "VERIFICATION_SYSTEM_CHANGED", p, "gate/policy/baseline/workflow/build or test configuration changed — independent review")
    if APPROVALS in changed_paths:
        f.add("INFO", "APPROVALS_PENDING", APPROVALS, "approvals in this change take effect only after it is merged by a reviewer")

    head_test_names = set()
    test_changes = [c for c in changed if is_test_file(c[1], policy) or is_test_file(c[2], policy)]
    if test_changes:
        for path in list_files(args.head):
            if is_test_file(path, policy):
                for n in extract_tests(read_at(args.head, path)):
                    head_test_names.add(n.split("#")[0])
    test_delta = 0
    for st, p, old in test_changes:
        test_delta += check_test_file(f, p, old, st, mb, args.head, policy, approvals, head_test_names)

    for st, p, old in changed:
        if st != "D" and p.endswith(".cs") and not is_test_file(p, policy):
            h = read_at(args.head, p) or ""
            b = read_at(mb, old) or ""
            if len(EMPTY_CATCH.findall(code_only(h))) > len(EMPTY_CATCH.findall(code_only(b))):
                f.add("REVIEW", "EMPTY_CATCH", p, "empty catch added in product code — errors may be hidden")

    check_workflows(f, mb, args.head, changed_paths, removed_paths, policy)
    check_imports(f, mb, args.head, changed, approvals)

    for p in sorted(changed_paths):
        if matches(p, policy["r2_paths"]):
            f.add("REVIEW", "R2_PATH_CHANGED", p, "safety/data-critical path — full regression and careful review")

    rows = [r for r in numstat(mb, args.head) if not matches(r[2], policy["budget"]["exclude"])]
    lines, files = sum(a + d for a, d, _ in rows), len(rows)
    if lines > policy["budget"]["lines"] or files > policy["budget"]["files"]:
        f.add("REVIEW", "CHANGE_BUDGET", "(diff)", f"{lines} changed lines in {files} files (warning threshold {policy['budget']['lines']} lines / {policy['budget']['files']} files) — consider splitting; not a stop")

    csproj_change = any(re.search(r"Tests?\.csproj$", p) for p in changed_paths)
    if (test_delta != 0 or csproj_change) and policy["test_count_doc"] not in changed_paths:
        f.add("REVIEW", "DOC_TEST_COUNTS", policy["test_count_doc"], f"test methods changed by {test_delta:+d} (or a test project changed) but the documented counts were not touched")

    sel = impacted(policy, changed)
    f.add("INFO", "IMPACTED", "(tests)", "FULL regression" if sel["mode"] == "FULL" else (", ".join(sel["projects"]) or "no tests needed"))
    f.emit(args.json)
    return 1 if f.count("BLOCK") else 0


def list_files(ref):
    if ref == WORKTREE:
        return run_git(["ls-files", "--cached", "--others", "--exclude-standard"]).splitlines()
    return run_git(["ls-tree", "-r", "--name-only", ref]).splitlines()


# ----------------------------------------------------------------------------- impacted tests
def impacted(policy, changed):
    imp = policy["impact"]
    projects, reasons, full = set(), [], False
    for st, p, old in changed:
        for path in {p, old}:
            if matches(path, imp["no_tests"]):
                continue
            if matches(path, imp["full"]):
                full = True
                reasons.append(f"{path}: shared/build/safety path")
                continue
            hit = [m for m in imp["map"] if path.startswith(m["prefix"])]
            if not hit:
                full = True
                reasons.append(f"{path}: no mapping (impact unclear)")
                continue
            for m in hit:
                projects.update(m["tests"])
    if full:
        return {"mode": "FULL", "projects": sorted(policy["all_test_projects"]), "reasons": reasons}
    return {"mode": "SELECTED" if projects else "NONE", "projects": sorted(projects), "reasons": reasons}


def cmd_impacted(args):
    mb, changed = changes(args.base, args.head)
    f = Findings()
    policy, _ = load_policy(mb, args.head, f)
    sel = impacted(policy, changed)
    if args.json:
        print(json.dumps(sel, ensure_ascii=False, indent=2))
    else:
        print(f"mode: {sel['mode']}")
        for r in sel["reasons"]:
            print(f"  reason: {r}")
        winonly = set(policy.get("windows_only_projects", []))
        for proj in sel["projects"]:
            note = "  # Windows only; real desktop automation — run only when allowed" if proj in winonly else ""
            print(f"  dotnet test --project {proj} -c Release --no-build{note}")
    return 0


# ----------------------------------------------------------------------------- TRX vs baseline
def cmd_trx(args):
    root = repo_root()
    with open(os.path.join(root, BASELINE), encoding="utf-8") as fh:
        baseline = json.load(fh).get(args.platform, {})
    counts = baseline.get("projects", {})
    found = {}
    for trx in glob.glob(os.path.join(args.results, "**", "*.trx"), recursive=True):
        tree = ET.parse(trx)
        ns = {"t": tree.getroot().tag.split("}")[0].strip("{")}
        c = tree.getroot().find(".//t:ResultSummary/t:Counters", ns)
        unit = tree.getroot().find(".//t:TestDefinitions/t:UnitTest", ns)
        if c is None or unit is None:
            continue
        asm = os.path.splitext(os.path.basename(unit.get("storage", "")))[0]
        row = found.setdefault(asm, {"total": 0, "notExecuted": 0, "failed": 0})
        row["total"] += int(c.get("total", 0))
        row["notExecuted"] += int(c.get("notExecuted", 0))
        row["failed"] += int(c.get("failed", 0))
    gha = os.environ.get("GITHUB_ACTIONS") == "true"
    warn = 0
    print(f"platform {args.platform}; baseline source: {baseline.get('source', '?')}")
    for asm in sorted(set(counts) | set(found)):
        b, r = counts.get(asm), found.get(asm)
        if r is None:
            print(f"[INFO  ] {asm}: no TRX in {args.results} (not run on this platform or step failed)")
            continue
        if b is None:
            print(f"[INFO  ] {asm}: {r['total']} tests, not in baseline (new project)")
            continue
        status = "ok"
        if r["total"] < b["discovered"]:
            status = f"FEWER than baseline {b['discovered']}"
        if r["notExecuted"] > b.get("max_not_executed", 0):
            status += f"; skipped {r['notExecuted']} > baseline {b.get('max_not_executed', 0)}"
        level = "INFO" if status == "ok" else "REVIEW"
        warn += level == "REVIEW"
        print(f"[{level:6}] {asm}: total {r['total']}, skipped {r['notExecuted']}, failed {r['failed']} — {status}")
        if gha and level == "REVIEW":
            print(f"::warning::TEST_COUNT {asm}: {status}")
    print(f"SUMMARY: {warn} project(s) to review (warnings only; failures are reported by the test steps)")
    return 0


def cmd_baseline(args):
    root = repo_root()
    with open(os.path.join(root, POLICY), encoding="utf-8") as fh:
        policy = json.load(fh)
    out = {}
    for proj in policy["all_test_projects"]:
        p = subprocess.run(["dotnet", "test", "--project", proj, "-c", "Release", "--no-build", "--list-tests"], capture_output=True, cwd=root)
        text = p.stdout.decode("utf-8", "replace")
        names = [l for l in text.splitlines() if re.match(r"^\s{2,}[A-Za-z_][\w.]*\.[\w]+", l)]
        out[os.path.basename(proj)] = {"discovered": len(names), "max_not_executed": 0, "rc": p.returncode}
    print(json.dumps({args.platform: {"source": "dotnet test --list-tests", "projects": out}}, ensure_ascii=False, indent=2))
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name in ("check", "impacted"):
        s = sub.add_parser(name)
        s.add_argument("--base", required=True)
        s.add_argument("--head", default="HEAD", help="commit-ish or WORKTREE (working tree incl. untracked)")
        s.add_argument("--json", action="store_true")
    s = sub.add_parser("trx")
    s.add_argument("--platform", required=True)
    s.add_argument("--results", required=True)
    s = sub.add_parser("baseline")
    s.add_argument("--platform", required=True)
    args = ap.parse_args()
    os.chdir(repo_root())
    return {"check": cmd_check, "impacted": cmd_impacted, "trx": cmd_trx, "baseline": cmd_baseline}[args.cmd](args)


if __name__ == "__main__":
    sys.exit(main())
