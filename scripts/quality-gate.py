#!/usr/bin/env python3
"""Quality gate for PC Control Center: judges a change against its base, without running the tests itself.

  check       --base REF [--head REF|WORKTREE]   static checks on the diff; exit 1 only on BLOCK findings
  impacted    --base REF [--head REF|WORKTREE]   which test projects a local run needs (or FULL)
  trx         --platform P --results DIR [--base REF]
                                                 compare TRX results with the platform baseline (exit 1 when a required
                                                 project has no/empty results or tests silently did not run)
  baseline    --platform P                       print listed test cases and source test methods per project
                                                 (exit 1 if any listing fails)
  doc-counts  [--ref REF]                        compare docs/VERIFICATION.md counts with the Windows baseline

Verdicts
  BLOCK   unapproved test disabling (Skip/SkipUnless added, commented-out test, new #if around tests, early return
          before assertions, gutted body, trivial assert, failures swallowed by a no-op catch), unapproved
          import-manifest rewrite, CI scope reduction judged per workflow file and job (test target, required check,
          required workflow, trigger removed; continue-on-error, test filter, ignored exit code, statically false if),
          gate self-test reduced.
  REVIEW  test removed, Theory data removed, fewer/changed asserts, conditional early return, change budget
          exceeded, verification-system files added/changed, pristine imported file modified, R2 path changed, CI
          constructs this script cannot read, test counts in docs. Needs a human or an independent audit.
  INFO    context (moved tests, new platform-conditional tests, impacted projects).

Self-protection and its limits
  * Policy and approvals are read from the BASE commit; approvals written in the same change do not count.
  * CI runs the BASE commit's copy of this script and baseline when they exist (quality-gate.yml, ci.yml TRX step).
  * A change that edits or deletes the workflow so this script never runs cannot be stopped from inside the
    repository: that needs required status checks / rulesets on GitHub (see the RC4.1 notes).
  * Workflow reading is a small indentation-based YAML subset, not a full YAML/Actions evaluator. Constructs it
    does not understand (anchors, reusable workflows, matrix-generated commands) are reported for review.
  * C# test reading is text-based (comment/string aware), not Roslyn: semantic weakening (plausible new expected
    values, helper-method assertion changes) is only flagged for review.

Standard library only. Reads git objects and files; writes nothing.
"""
import argparse
import glob
import hashlib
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
    args = ["diff", "--name-status", "-z", "-M", mb] + ([] if head == WORKTREE else [head])
    parts = run_git(args).split("\0")
    out, i = [], 0
    while i < len(parts) and parts[i]:
        st = parts[i][0]
        if st in "RC":
            out.append(("R" if st == "R" else "A", parts[i + 2], parts[i + 1]))
            i += 3
        else:
            out.append((st, parts[i + 1], parts[i + 1]))
            i += 2
    if head == WORKTREE:
        out += [("A", p, p) for p in run_git(["ls-files", "--others", "--exclude-standard"]).splitlines() if p]
    return mb, out


def numstat(mb, head):
    """[(added, deleted, new_path)] with renames parsed from -z output (no brace-path guessing)."""
    args = ["diff", "--numstat", "-z", "-M", mb] + ([] if head == WORKTREE else [head])
    parts = run_git(args).split("\0")
    rows, i = [], 0
    while i < len(parts) and parts[i]:
        a, d, path = parts[i].split("\t", 2)
        if path == "":  # rename: next two fields are old and new path
            path = parts[i + 2]
            i += 3
        else:
            i += 1
        rows.append((0 if a == "-" else int(a), 0 if d == "-" else int(d), path))
    if head == WORKTREE:
        root = repo_root()
        for p in run_git(["ls-files", "--others", "--exclude-standard"]).splitlines():
            try:
                with open(os.path.join(root, p), encoding="utf-8", errors="replace") as fh:
                    rows.append((sum(1 for _ in fh), 0, p))
            except OSError:
                rows.append((0, 0, p))
    return rows


def list_files(ref):
    if ref == WORKTREE:
        return run_git(["ls-files", "--cached", "--others", "--exclude-standard"]).splitlines()
    return run_git(["ls-tree", "-r", "--name-only", ref]).splitlines()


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


def matches(path, patterns):
    for pat in patterns:
        if pat.endswith("/") and path.startswith(pat):
            return True
        if re.fullmatch(glob_to_re(pat), path):
            return True
    return False


# ----------------------------------------------------------------------------- findings
class Findings:
    def __init__(self):
        self.items = []

    def add(self, level, code, path, msg):
        self.items.append({"level": level, "code": code, "path": path, "msg": msg})

    def count(self, level):
        return sum(1 for f in self.items if f["level"] == level)

    def emit(self, as_json=False, title="Quality gate"):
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
                fh.write(f"### {title}\n\n" + summary + "\n\n")
                for f in self.items:
                    if f["level"] != "INFO":
                        fh.write(f"- **{f['level']}** `{f['code']}` {f['path']}: {f['msg']}\n")


# ----------------------------------------------------------------------------- C# text helpers
TEST_ATTR = re.compile(r"\[(?:Fact|Theory)\b[^\]]*\]")
SIGNATURE = re.compile(r"(?:(?:public|internal|private|protected|static|async|override|virtual)\s+)*(?:Task|ValueTask|void)\s+(\w+)\s*\(")
ASSERT = re.compile(r"\bAssert\.(?!Skip)\w+\s*\(|\.Should\(\)|\bVerify\w*\s*\(")
SKIP_BODY = re.compile(r"\bAssert\.Skip(?:Unless|When)?\s*\(")
UNCONDITIONAL_SKIP = re.compile(r"\bAssert\.Skip\s*\(|\bSkip\s*=|\bExplicit\s*=\s*true")
TRIVIAL_ASSERT = re.compile(
    r"Assert\.(?:True\s*\(\s*true\s*[,)]|False\s*\(\s*false\s*[,)]"
    r"|True\s*\(\s*([\w.]+)\s*==\s*\1\s*[,)]"
    r"|(?:Equal|StrictEqual|Same|Equivalent)\s*\(\s*([^,()]+?)\s*,\s*\2\s*[,)])")
EMPTY_CATCH = re.compile(r"catch\s*(?:\([^)]*\))?\s*(?:when\s*\([^)]*\)\s*)?\{\s*\}")
DATA_ATTR = re.compile(r"\[(?:InlineData|MemberData|ClassData)\b")
PREPROC_IF = re.compile(r"^\s*#\s*(?:if|elif)\b(.*)$", re.M)
BROAD_EXC = {"", "exception", "system.exception", "xunitexception", "xunit.sdk.xunitexception"}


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
            j += 1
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


def code_only(text):
    return strip_comments_keep_layout(text)


def match_brace(code, k):
    """Index of the brace that closes the one at k (code must be comment/string-free)."""
    depth, e = 0, k
    while e < len(code):
        if code[e] == "{":
            depth += 1
        elif code[e] == "}":
            depth -= 1
            if depth == 0:
                return e
        e += 1
    return len(code) - 1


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
            body = src[k + 1:match_brace(clean, k)]
        else:
            continue
        name = sig.group(1)
        key, n = name, 2
        while key in tests:
            key, n = f"{name}#{n}", n + 1
        tests[key] = {"attr": src[m.start():sig.start()], "body": body}
    return tests


def skip_count(t):
    return len(SKIP_BODY.findall(code_only(t["body"]))) + len(re.findall(r"\bSkip\s*=|\bExplicit\s*=\s*true", t["attr"]))


def real_asserts(body):
    """Assertions that can fail (tautologies like Assert.True(true) or Assert.Equal(1, 1) do not count)."""
    code = code_only(body)
    return len(ASSERT.findall(code)) - len(TRIVIAL_ASSERT.findall(code))


def assert_lines(body):
    return Counter(line.strip() for line in code_only(body).splitlines() if ASSERT.search(line))


def top_level_statements(body):
    """Statements at nesting depth 0 of a method body, in order, with their start offsets (code only)."""
    code = code_only(body)
    out, depth, start = [], 0, 0
    for i, ch in enumerate(code):
        if ch in "({[":
            depth += 1
        elif ch in ")}]":
            depth -= 1
            if depth == 0 and ch == "}":
                seg = code[start:i + 1].strip()
                if seg:
                    out.append((start, seg))
                start = i + 1
        elif ch == ";" and depth == 0:
            seg = code[start:i + 1].strip()
            if seg:
                out.append((start, seg))
            start = i + 1
    return out


def early_return(body):
    """('BLOCK'|'REVIEW'|None): a top-level return placed before at least one assertion."""
    code = code_only(body)
    asserts = [m.start() for m in ASSERT.finditer(code)]
    if not asserts:
        return None
    last = asserts[-1]
    for pos, seg in top_level_statements(body):
        if pos >= last:
            break
        if re.match(r"return\b", seg):
            return "BLOCK"
        if re.match(r"if\s*\(", seg) and re.search(r"\breturn\b", seg) and not ASSERT.search(seg):
            return "REVIEW"
    return None


def commented_test_attrs(src):
    """[Fact]/[Theory] attributes that sit inside // or /* */ comments."""
    return len(TEST_ATTR.findall(src)) - len(TEST_ATTR.findall(code_only(src)))


def swallowed_assertions(src):
    """(blocking, review) counts of try blocks whose assertions are caught by a broad catch that does not rethrow."""
    code = code_only(src)
    block = review = 0
    for m in re.finditer(r"\btry\s*\{", code):
        k = code.index("{", m.start())
        e = match_brace(code, k)
        try_body = code[k + 1:e]
        pos = e + 1
        clauses = []
        while True:
            c = re.match(r"\s*catch\s*(?:\(\s*([\w.]*)[^)]*\))?\s*(?:when\s*\((?:[^()]|\([^()]*\))*\)\s*)?\{", code[pos:])
            if not c:
                break
            cb = pos + c.end() - 1
            ce = match_brace(code, cb)
            clauses.append(((c.group(1) or "").lower(), code[cb + 1:ce]))
            pos = ce + 1
        if not clauses or not ASSERT.search(try_body):
            continue
        hit_block = hit_review = False
        for typ, cbody in clauses:
            if typ not in BROAD_EXC:
                continue
            if re.search(r"\bthrow\b", cbody) or ASSERT.search(cbody) or re.search(r"\bAssert\.Fail\b", cbody):
                continue
            stmts = [s.strip() for s in cbody.split(";") if s.strip()]
            if all(re.fullmatch(r"(?:_\s*=.*|return|continue|break)", s) for s in stmts):
                hit_block = True
            else:
                hit_review = True
        block += hit_block
        review += hit_review and not hit_block
    return block, review


def is_test_file(path, policy):
    return path.endswith(".cs") and matches(path, policy["test_paths"])


def approved(approvals, kind, path, name=None):
    for a in approvals.get(kind) or []:
        if a.get("file") in (None, path) and a.get("test") in (None, name):
            return a
    return None


def check_test_file(f, path, old_path, status, base_ref, head_ref, policy, approvals, head_test_names):
    base_src = None if status == "A" else read_at(base_ref, old_path)
    head_src = None if status == "D" else read_at(head_ref, path)
    bt, ht = extract_tests(base_src), extract_tests(head_src)
    allowed_syms = set(policy.get("allowed_test_preprocessor_symbols", []))

    for name in sorted(set(bt) - set(ht)):
        if name.split("#")[0] in head_test_names:
            f.add("INFO", "TEST_MOVED", path, f"{name} no longer here but a test with that name exists elsewhere")
        else:
            f.add("REVIEW", "TEST_REMOVED", path, f"{name} removed (consolidation/refactor is fine; give the reason)")

    data_delta = 0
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
        er_b, er_h = early_return(b["body"]), early_return(h["body"])
        if er_h == "BLOCK" and er_b != "BLOCK":
            f.add("BLOCK", "TEST_EARLY_RETURN", path, f"{name}: unconditional return added before assertions — they can no longer run")
        elif er_h == "REVIEW" and er_b is None:
            f.add("REVIEW", "TEST_CONDITIONAL_RETURN", path, f"{name}: conditional return added before assertions")
        ba, ha = real_asserts(b["body"]), real_asserts(h["body"])
        hb = code_only(h["body"]).strip()
        if ba > 0 and ha == 0 and (not hb or re.fullmatch(r"(?:\s*(?:Assert\.\w+\s*\([^;]*\)|return)\s*;)*\s*", hb)):
            f.add("BLOCK", "TEST_GUTTED", path, f"{name}: body reduced to nothing/return/tautological assertions")
        elif ha < ba:
            f.add("REVIEW", "ASSERT_REDUCED", path, f"{name}: asserts {ba} -> {ha}")
        bl, hl = assert_lines(b["body"]), assert_lines(h["body"])
        if (bl - hl) and ha >= ba:
            f.add("REVIEW", "ASSERTION_CHANGED", path, f"{name}: existing assertion lines replaced (expected values/spec?) — reviewer or audit-pack")
        bd, hd = len(DATA_ATTR.findall(code_only(b["attr"]))), len(DATA_ATTR.findall(code_only(h["attr"])))
        if hd < bd:
            data_delta += hd - bd
            f.add("REVIEW", "THEORY_DATA_REMOVED", path, f"{name}: data rows {bd} -> {hd} (dropping a failing case would hide it)")

    for name in sorted(set(ht) - set(bt)):
        h = ht[name]
        if UNCONDITIONAL_SKIP.search(h["attr"]) or UNCONDITIONAL_SKIP.search(code_only(h["body"])):
            f.add("REVIEW", "NEW_TEST_DISABLED", path, f"{name} is new but skipped unconditionally")
        elif skip_count(h):
            f.add("INFO", "NEW_PLATFORM_TEST", path, f"{name} is new and platform-conditional")

    if base_src is not None and head_src is not None:
        b_file = len(SKIP_BODY.findall(code_only(base_src)))
        h_file = len(SKIP_BODY.findall(code_only(head_src)))
        b_in = sum(len(SKIP_BODY.findall(code_only(t["body"]))) for t in bt.values())
        h_in = sum(len(SKIP_BODY.findall(code_only(t["body"]))) for t in ht.values())
        if (h_file - h_in) > (b_file - b_in) and not approved(approvals, "test_disable", path):
            f.add("BLOCK", "CLASS_SKIP_ADDED", path, "Assert.Skip* added outside test bodies (constructor/helper) — disables existing tests")
        if commented_test_attrs(head_src) > commented_test_attrs(base_src):
            f.add("BLOCK", "TEST_COMMENTED_OUT", path, "a [Fact]/[Theory] attribute was commented out (// or /* */)")

        def syms(src):
            return Counter(m.group(1).strip() for m in PREPROC_IF.finditer(src))
        new_dirs = syms(head_src) - syms(base_src)
        bad = [s for s in new_dirs.elements() if not (set(re.findall(r"[A-Za-z_]\w*", s)) <= allowed_syms and s)]
        if bad:
            f.add("BLOCK", "TEST_CONDITIONAL_COMPILATION", path, f"new #if/#elif in a test file ({', '.join(sorted(set(bad)))}) — can compile tests out; allowed symbols: {sorted(allowed_syms) or 'none'}")
    if head_src is not None:
        b_triv = len(TRIVIAL_ASSERT.findall(code_only(base_src or "")))
        if len(TRIVIAL_ASSERT.findall(code_only(head_src))) > b_triv:
            f.add("BLOCK", "TRIVIAL_ASSERT", path, "tautological assertion added (Assert.True(true), Assert.Equal(x, x), ...)")
        bb, br = swallowed_assertions(base_src or "")
        hb_, hr = swallowed_assertions(head_src)
        if hb_ > bb:
            f.add("BLOCK", "ASSERT_FAILURE_SWALLOWED", path, "assertions inside try with a broad no-op catch — the test can no longer fail")
        elif hr > br:
            f.add("REVIEW", "ASSERT_FAILURE_CAUGHT", path, "assertions inside try with a broad catch that neither rethrows nor asserts")
        elif len(EMPTY_CATCH.findall(code_only(head_src))) > len(EMPTY_CATCH.findall(code_only(base_src or ""))):
            f.add("REVIEW", "EMPTY_CATCH_IN_TEST", path, "empty catch added in a test file (cleanup is fine; check it hides no failure)")
    return (len(ht) - len(bt)) + data_delta


# ----------------------------------------------------------------------------- workflow reading (YAML subset)
def strip_yaml_comment(line):
    out, q = [], None
    for i, ch in enumerate(line):
        if q:
            out.append(ch)
            if ch == q:
                q = None
            continue
        if ch in "'\"":
            q = ch
        elif ch == "#" and (i == 0 or line[i - 1] in " \t"):
            break
        out.append(ch)
    return "".join(out).rstrip()


def _indent(s):
    return len(s) - len(s.lstrip(" "))


def _block_end(lines, i, key_indent):
    j = i
    while j < len(lines) and (not lines[j].strip() or _indent(lines[j]) > key_indent):
        j += 1
    return j


def _parse_map(lines, a, b):
    """{key: {"value": str, "block": [lines], "span": (start, end)}} for the shallowest keys in lines[a:b]."""
    keys = [i for i in range(a, b) if lines[i].strip()]
    if not keys:
        return {}
    ki = min(_indent(lines[i]) for i in keys)
    d, i = {}, a
    while i < b:
        line = lines[i]
        if not line.strip() or _indent(line) != ki or ":" not in line:
            i += 1
            continue
        k, v = line.strip().split(":", 1)
        k, v = k.strip().strip("'\""), v.strip()
        j = _block_end(lines, i + 1, ki)
        if k in d:
            d[k]["values"].append(v)
            d.setdefault("\0dups", []).append(k)
        else:
            d[k] = {"value": v, "block": [lines[x] for x in range(i + 1, min(j, b))], "span": (i + 1, min(j, b)), "values": [v]}
        i = j
    return d


def _steps(lines):
    """Split a steps: block into per-step maps."""
    items = [i for i, l in enumerate(lines) if l.strip().startswith("- ")]
    if not items:
        return []
    ii = min(_indent(lines[i]) for i in items)
    starts = [i for i in items if _indent(lines[i]) == ii]
    steps = []
    for n, s in enumerate(starts):
        e = starts[n + 1] if n + 1 < len(starts) else len(lines)
        chunk = list(lines[s:e])
        chunk[0] = chunk[0].replace("- ", "  ", 1)
        steps.append(_parse_map(chunk, 0, len(chunk)))
    return steps


def _scalar(m, key):
    if key not in m:
        return None
    v = m[key]["value"]
    if v in ("|", "|-", "|+", ">", ">-", ">+") or v == "":
        return "\n".join(x.strip() for x in m[key]["block"])
    return v.strip().strip("'\"") if not v.startswith("${{") else v


def _join_continuations(run):
    return re.sub(r"(?:\\|`)\s*\n\s*", " ", run or "")


def parse_workflow(text):
    lines = [strip_yaml_comment(l) for l in text.replace("\r\n", "\n").split("\n")]
    wf = {"triggers": set(), "jobs": {}, "unparsed": []}
    joined = "\n".join(lines)
    if re.search(r"(?:^|[\s\[,])[&*][A-Za-z_][\w-]*", joined):
        wf["unparsed"].append("YAML anchor/alias")
    top = _parse_map(lines, 0, len(lines))
    on = top.get("on") or top.get("true") or top.get('"on"')
    if on:
        if on["value"]:
            wf["triggers"].update(t for t in re.split(r"[\[\],\s]+", on["value"]) if t)
        else:
            for t in [x.strip() for x in on["block"] if x.strip()]:
                if _indent(t) == 0:
                    pass
            sub = _parse_map(on["block"], 0, len(on["block"]))
            wf["triggers"].update(sub.keys())
            wf["triggers"].update(x.strip()[2:].strip() for x in on["block"] if x.strip().startswith("- "))
    jobs = top.get("jobs")
    if jobs:
        jm = _parse_map(jobs["block"], 0, len(jobs["block"]))
        for jid, j in jm.items():
            body = _parse_map(j["block"], 0, len(j["block"]))
            job = {"if": _scalar(body, "if"), "coe": _scalar(body, "continue-on-error"), "uses": _scalar(body, "uses"), "steps": []}
            if job["uses"]:
                wf["unparsed"].append(f"job {jid} calls a reusable workflow")
            if "strategy" in body:
                wf["unparsed"].append(f"job {jid} uses a matrix/strategy")
            if "steps" in body:
                for st in _steps(body["steps"]["block"]):
                    run = _join_continuations(_scalar(st, "run"))
                    dups = sorted(set(st.get("\0dups", [])))
                    if dups:
                        wf["unparsed"].append("job %s step %r repeats key(s) %s" % (jid, _scalar(st, "name"), dups))
                    job["steps"].append({"name": _scalar(st, "name"), "if": _scalar(st, "if"), "coe": _scalar(st, "continue-on-error"),
                                         "if_all": st["if"]["values"] if "if" in st else [],
                                         "coe_all": st["continue-on-error"]["values"] if "continue-on-error" in st else [],
                                         "run": run, "uses": _scalar(st, "uses")})
            wf["jobs"][jid] = job
    return wf


def test_targets(run):
    out = []
    for m in re.finditer(r"\bdotnet\s+test\b([^\n;|&]*)", run or ""):
        args = m.group(1).split()
        tgt = None
        for i, a in enumerate(args):
            if a == "--project" and i + 1 < len(args):
                tgt = args[i + 1]
                break
        if tgt is None:
            pos = [a for a in args if not a.startswith("-")]
            tgt = pos[0] if pos else "(solution)"
        out.append(tgt.strip("'\""))
    return out


FILTER_RE = re.compile(r"--(?:filter|treenode-filter|filter-(?:class|method|trait|not-trait|namespace|not-class|not-method|not-namespace|query|uid))\b|\s-(?:trait|notrait|class|method|namespace|noclass|nomethod|nonamespace)\b")
IGNORE_RE = re.compile(r"\|\|\s*(?:true|exit\s+0|:|\$true)\b|;\s*exit\s+0\b|--ignore-exit-code\b|\$LASTEXITCODE\s*=\s*0|\bexit\s+0\s*$|-ErrorAction\s+SilentlyContinue", re.M)


def static_false(cond):
    if cond is None:
        return False
    c = cond.strip()
    if c in ("false", "${{ false }}", "${{false}}", "0", "${{ 0 }}", "${{ !true }}"):
        return True
    m = re.fullmatch(r"\$\{\{\s*('?[\w.-]+'?)\s*==\s*('?[\w.-]+'?)\s*\}\}", c)
    if m and m.group(1) != m.group(2) and all(re.fullmatch(r"'[\w.-]*'|\d+(?:\.\d+)?|true|false", x) for x in m.groups()):
        return True
    return False


def unsafe_coe(v):
    return v is not None and v.strip() not in ("false", "${{ false }}", "${{false}}")


def step_key(step, idx):
    return step["name"] or (step["run"] or step["uses"] or f"#{idx}").splitlines()[0][:80]


def list_workflows(ref):
    if ref == WORKTREE:
        root = repo_root()
        return sorted(os.path.relpath(p, root).replace("\\", "/") for p in glob.glob(os.path.join(root, ".github", "workflows", "*.y*ml")))
    return [p for p in run_git(["ls-tree", "-r", "--name-only", ref, ".github/workflows"]).splitlines() if p.endswith((".yml", ".yaml"))]


def check_workflows(f, mb, head, changed_paths, removed_paths, policy):
    base_wf = {p: parse_workflow(read_at(mb, p) or "") for p in list_workflows(mb)}
    head_wf = {p: parse_workflow(read_at(head, p) or "") for p in list_workflows(head)}
    required_cmds = policy.get("required_ci_commands", [])

    for wf in policy.get("required_workflows", []):
        if wf in base_wf and wf not in head_wf:
            f.add("BLOCK", "CI_WORKFLOW_REMOVED", wf, "a required workflow was deleted (branch protection must also require it)")
    for p, hw in head_wf.items():
        if p in changed_paths and hw["unparsed"]:
            f.add("REVIEW", "CI_UNPARSED_CONSTRUCT", p, "; ".join(hw["unparsed"]) + " — this gate does not evaluate it")

    for p, bw in base_wf.items():
        hw = head_wf.get(p)
        if hw is None:
            continue
        if p in policy.get("required_workflows", []):
            for trig in ("push", "pull_request"):
                if trig in bw["triggers"] and trig not in hw["triggers"]:
                    f.add("BLOCK", "CI_TRIGGER_REMOVED", p, f"trigger '{trig}' removed from a required workflow")
        for jid, bj in bw["jobs"].items():
            hj = hw["jobs"].get(jid)
            b_targets = Counter(t for s in bj["steps"] for t in test_targets(s["run"]))
            b_cmds = {c for c in required_cmds if any(c in (s["run"] or "") for s in bj["steps"])}
            if hj is None:
                if b_targets or b_cmds:
                    f.add("BLOCK", "CI_JOB_REMOVED", f"{p}#{jid}", "a job that ran tests or required checks is gone (renamed jobs need review too)")
                continue
            h_targets = Counter(t for s in hj["steps"] for t in test_targets(s["run"]))
            for t, n in (b_targets - h_targets).items():
                if any(rp.startswith(t.rstrip("/") + "/") for rp in removed_paths):
                    f.add("REVIEW", "TEST_PROJECT_REMOVED", f"{p}#{jid}", f"{t}: test project and its CI step removed together")
                else:
                    f.add("BLOCK", "CI_TEST_TARGET_REMOVED", f"{p}#{jid}", f"{t} no longer runs in this job ({n} step(s) fewer) — other jobs/platforms do not count")
            h_cmds = {c for c in required_cmds if any(c in (s["run"] or "") for s in hj["steps"])}
            for c in sorted(b_cmds - h_cmds):
                f.add("BLOCK", "CI_CHECK_REMOVED", f"{p}#{jid}", f"required check no longer runs in this job: {c}")
            if static_false(hj["if"]) and not static_false(bj["if"]):
                f.add("BLOCK", "CI_JOB_DISABLED", f"{p}#{jid}", f"job condition is always false: {hj['if']}")
            elif hj["if"] != bj["if"]:
                f.add("REVIEW", "CI_JOB_CONDITION_CHANGED", f"{p}#{jid}", f"job condition {bj['if']!r} -> {hj['if']!r}")
            if unsafe_coe(hj["coe"]) and hj["coe"] != bj["coe"]:
                f.add("BLOCK", "CI_CONTINUE_ON_ERROR", f"{p}#{jid}", f"job continue-on-error: {hj['coe']}")
            base_steps = {step_key(s, i): s for i, s in enumerate(bj["steps"])}
            for i, s in enumerate(hj["steps"]):
                relevant = test_targets(s["run"]) or any(c in (s["run"] or "") for c in required_cmds)
                if not relevant:
                    continue
                bs = base_steps.get(step_key(s, i), {"if": None, "coe": None, "run": ""})
                where = f"{p}#{jid}: {step_key(s, i)}"
                coe_vals = s.get("coe_all") or []
                if any(unsafe_coe(v) for v in coe_vals) and coe_vals != (bs.get("coe_all") or []):
                    f.add("BLOCK", "CI_CONTINUE_ON_ERROR", where, f"continue-on-error: {', '.join(coe_vals)} on a test/check step")
                if_vals = s.get("if_all") or []
                if any(static_false(v) for v in if_vals) and not any(static_false(v) for v in (bs.get("if_all") or [])):
                    f.add("BLOCK", "CI_STEP_DISABLED", where, f"step condition is always false: {', '.join(if_vals)}")
                elif step_key(s, i) in base_steps and s["if"] != bs["if"]:
                    f.add("REVIEW", "CI_STEP_CONDITION_CHANGED", where, f"condition {bs['if']!r} -> {s['if']!r}")
                new_filter = set(FILTER_RE.findall(s["run"] or "")) - set(FILTER_RE.findall(bs["run"] or ""))
                if new_filter and test_targets(s["run"]):
                    f.add("BLOCK", "CI_TEST_FILTER", where, f"test filter added: {', '.join(sorted(x.strip() for x in new_filter))}")
                new_ignore = set(IGNORE_RE.findall(s["run"] or "")) - set(IGNORE_RE.findall(bs["run"] or ""))
                if new_ignore:
                    f.add("BLOCK", "CI_FAILURE_IGNORED", where, f"exit code ignored: {', '.join(sorted(x.strip() for x in new_ignore))}")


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
        return
    for src in json.loads(base_manifest)["sources"]:
        prefix = f"modules/{src['dir']}/"
        for st, p, old in changed:
            if not old.startswith(prefix):
                continue
            digest = src["files"].get(old[len(prefix):])
            if not digest:
                continue
            base_bytes = read_at(mb, old, binary=True)
            if base_bytes is not None and hashlib.sha256(base_bytes).hexdigest() == digest:
                f.add("REVIEW", "PRISTINE_IMPORT_MODIFIED", old, f"file of {src['id']} was still identical to its origin commit; changed now — run that module's full regression")


# ----------------------------------------------------------------------------- policy, docs
def load_policy(mb, head, f):
    raw = read_at(mb, POLICY)
    if raw is None:
        raw = read_at(head, POLICY)
        if raw is None:
            raise SystemExit(f"no {POLICY} on base or head")
        f.add("REVIEW", "GATE_POLICY_FROM_HEAD", POLICY, "base has no policy yet (this change introduces the gate); judged with this change's policy — trust comes from review, see RC4.1 notes")
    approvals_raw = read_at(mb, APPROVALS)
    return json.loads(raw), json.loads(approvals_raw) if approvals_raw else {}


def doc_count_rows(text, policy):
    """{assembly: documented count} from the Windows column of docs/VERIFICATION.md (labels mapped in policy)."""
    out = {}
    for label, asm in policy.get("doc_count_labels", {}).items():
        m = re.search(r"^\|\s*" + re.escape(label) + r"[^|\n]*?(\d+)", text or "", re.M)
        if m:
            out[asm] = int(m.group(1))
    return out


def load_baseline(ref, f=None):
    raw = read_at(ref, BASELINE) if ref else None
    if raw is None:
        with open(os.path.join(repo_root(), BASELINE), encoding="utf-8") as fh:
            raw = fh.read()
        if f is not None and ref:
            f.add("REVIEW", "BASELINE_FROM_HEAD", BASELINE, f"no baseline at {ref}; using this checkout's baseline")
    return json.loads(raw)


def cases_of(b):
    return b.get("cases_listed", b.get("discovered", 0))


def cmd_check(args):
    f = Findings()
    mb, changed = changes(args.base, args.head)
    policy, approvals = load_policy(mb, args.head, f)
    changed_paths = {p for _, p, _ in changed}
    removed_paths = {old for st, p, old in changed if st in ("D", "R")}

    for st, p, old in sorted(changed, key=lambda c: c[1]):
        if matches(p, policy["verification_system_paths"]) or matches(old, policy["verification_system_paths"]):
            if st == "A" and not matches(p, policy.get("review_on_add", [])):
                f.add("INFO", "VERIFICATION_FILE_ADDED", p, "new test project/configuration file (adds checks; edits and removals are reviewed)")
            else:
                f.add("REVIEW", "VERIFICATION_SYSTEM_CHANGED", p, "gate/policy/baseline/workflow/build or test configuration added or changed — independent review")
    if APPROVALS in changed_paths:
        f.add("INFO", "APPROVALS_PENDING", APPROVALS, "approvals in this change take effect only after it is merged by a reviewer")

    st_file = policy.get("gate_selftest")
    if st_file:
        def scen(ref, path):
            return len(re.findall(r'^\s*\("S\d+', read_at(ref, path) or "", re.M))
        b_n, h_n = scen(mb, st_file), scen(args.head, st_file)
        if b_n and h_n < b_n:
            f.add("BLOCK", "GATE_SELFTEST_REDUCED", st_file, f"gate self-test scenarios {b_n} -> {h_n}")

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

    doc = policy["test_count_doc"]
    csproj_change = any(re.search(r"Tests?\.csproj$", p) for p in changed_paths)
    if (test_delta != 0 or csproj_change) and doc not in changed_paths:
        f.add("REVIEW", "DOC_TEST_COUNTS", doc, f"test cases changed by {test_delta:+d} (or a test project changed) but the documented counts were not touched")
    if test_delta != 0 or csproj_change or doc in changed_paths or BASELINE in changed_paths:
        documented = doc_count_rows(read_at(args.head, doc), policy)
        base_counts = load_baseline(args.head).get("windows", {}).get("projects", {})
        diffs = [f"{a}: doc {n} vs listed {cases_of(base_counts[a])}" for a, n in documented.items() if a in base_counts and n != cases_of(base_counts[a])]
        if diffs:
            f.add("REVIEW", "DOC_TEST_COUNTS_MISMATCH", doc, "; ".join(diffs))

    sel = impacted(policy, changed)
    f.add("INFO", "IMPACTED", "(tests)", "FULL regression" if sel["mode"] == "FULL" else (", ".join(sel["projects"]) or "no tests needed"))
    f.emit(args.json)
    return 1 if f.count("BLOCK") else 0


# ----------------------------------------------------------------------------- impacted tests
def impacted(policy, changed):
    imp = policy["impact"]
    projects, reasons, full = set(), [], False
    for st, p, old in changed:
        for path in sorted({p, old}):
            if matches(path, imp["no_tests"]):
                continue
            if matches(path, imp["full"]) or matches(path, policy["r2_paths"]):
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
def read_trx(results):
    found = {}
    for trx in glob.glob(os.path.join(results, "**", "*.trx"), recursive=True):
        try:
            tree = ET.parse(trx)
        except ET.ParseError:
            found.setdefault("(unreadable)", []).append(trx)
            continue
        root = tree.getroot()
        ns = {"t": root.tag.split("}")[0].strip("{")} if root.tag.startswith("{") else {"t": ""}
        pfx = "t:" if ns["t"] else ""
        c = root.find(f".//{pfx}ResultSummary/{pfx}Counters", ns)
        unit = root.find(f".//{pfx}TestDefinitions/{pfx}UnitTest", ns)
        # storage is a Windows path in TRX files; split on both separators so Linux runners read it too
        asm = os.path.splitext(re.split(r"[\\/]", unit.get("storage", ""))[-1])[0] if unit is not None else "(no test definitions)"
        row = found.setdefault(asm, {"total": 0, "executed": 0, "passed": 0, "failed": 0, "notExecuted": 0, "files": 0})
        row["files"] += 1
        if c is not None:
            for k in ("total", "executed", "passed", "failed", "notExecuted"):
                row[k] += int(c.get(k, 0) or 0)
    return found


def cmd_trx(args):
    f = Findings()
    policy_raw = read_at(args.base, POLICY) if args.base else None
    policy = json.loads(policy_raw) if policy_raw else json.load(open(os.path.join(repo_root(), POLICY), encoding="utf-8"))
    baseline = load_baseline(args.base, f).get(args.platform, {})
    counts = baseline.get("projects", {})
    required = policy.get("trx_required", {}).get(args.platform, [])
    found = read_trx(args.results)
    print(f"platform {args.platform}; baseline: {baseline.get('source', '?')}")
    for asm in sorted(set(counts) | set(found) | set(required)):
        r, b = found.get(asm), counts.get(asm)
        if asm in ("(unreadable)",):
            f.add("BLOCK", "TRX_UNREADABLE", asm, f"{len(r)} TRX file(s) could not be parsed")
            continue
        if asm == "(no test definitions)":
            f.add("BLOCK" if r and r["total"] == 0 else "REVIEW", "TRX_EMPTY", asm, f"{r['files']} TRX file(s) without test definitions (total {r['total']})")
            continue
        if r is None:
            if asm in required:
                f.add("BLOCK", "TRX_MISSING", asm, "required project produced no TRX — its tests did not run")
            else:
                f.add("INFO", "TRX_NOT_RUN", asm, "no TRX (not required on this platform)")
            continue
        if r["total"] == 0:
            f.add("BLOCK", "TRX_EMPTY", asm, "TRX with 0 tests")
            continue
        silent = r["total"] - r["executed"] - r["notExecuted"]
        if silent > 0:
            f.add("BLOCK", "TRX_NOT_EXECUTED", asm, f"{silent} of {r['total']} tests neither executed nor reported as skipped (executed {r['executed']}, skipped {r['notExecuted']})")
        if r["failed"]:
            f.add("INFO", "TRX_FAILED", asm, f"{r['failed']} failed (reported by the test step itself)")
        if b is None:
            f.add("INFO", "TRX_NEW_PROJECT", asm, f"{r['total']} tests, not in baseline")
            continue
        if r["total"] < cases_of(b):
            f.add("REVIEW", "TRX_FEWER_THAN_BASELINE", asm, f"{r['total']} test cases ran, baseline lists {cases_of(b)}")
        allowed = b.get("allowed_not_executed", b.get("max_not_executed", 0))
        if r["notExecuted"] > allowed:
            f.add("REVIEW", "TRX_SKIPPED_ABOVE_BASELINE", asm, f"skipped {r['notExecuted']} > allowed {allowed} on {args.platform}")
        if silent <= 0:
            f.add("INFO", "TRX_OK", asm, f"total {r['total']}, executed {r['executed']}, passed {r['passed']}, failed {r['failed']}, skipped {r['notExecuted']}")
    f.emit(False, title=f"Test results vs {args.platform} baseline")
    return 1 if f.count("BLOCK") else 0


def cmd_baseline(args):
    root = repo_root()
    with open(os.path.join(root, POLICY), encoding="utf-8") as fh:
        policy = json.load(fh)
    out, failed = {}, []
    for proj in policy["all_test_projects"]:
        p = subprocess.run(["dotnet", "test", "--project", proj, "-c", "Release", "--no-build", "--list-tests"], capture_output=True, cwd=root)
        text = p.stdout.decode("utf-8", "replace")
        names = [l for l in text.splitlines() if re.match(r"^\s{2,}[A-Za-z_][\w.]*\.[\w]+", l)]
        methods = 0
        for fpath in list_files("HEAD"):
            if fpath.startswith(proj + "/") and fpath.endswith(".cs"):
                methods += len(extract_tests(read_at("HEAD", fpath)))
        out[os.path.basename(proj)] = {"cases_listed": len(names), "methods_in_source": methods, "allowed_not_executed": 0}
        if p.returncode != 0 or not names:
            failed.append(f"{proj} (rc={p.returncode}, listed={len(names)})")
    print(json.dumps({args.platform: {"source": "dotnet test --list-tests (cases incl. Theory rows) + [Fact]/[Theory] methods in source", "projects": out}}, ensure_ascii=False, indent=2))
    if failed:
        print("BASELINE FAILED: " + "; ".join(failed), file=sys.stderr)
        return 1
    return 0


def cmd_doc_counts(args):
    ref = args.ref or "HEAD"
    policy = json.loads(read_at(ref, POLICY) or open(os.path.join(repo_root(), POLICY), encoding="utf-8").read())
    documented = doc_count_rows(read_at(ref, policy["test_count_doc"]), policy)
    bl = load_baseline(ref)
    win = bl.get("windows", {}).get("projects", {})
    print(f"{'project':32} {'doc':>5} {'win cases':>10} {'win methods':>12}  note")
    for asm in sorted(set(documented) | set(win)):
        d, w = documented.get(asm), win.get(asm, {})
        note = "" if d is None or d == cases_of(w) else "MISMATCH"
        print(f"{asm:32} {d if d is not None else '-':>5} {cases_of(w) if w else '-':>10} {w.get('methods_in_source', '-'):>12}  {note}")
    print("linux: " + bl.get("linux", {}).get("source", "not measured"))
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
    s.add_argument("--base", help="read policy and baseline from this commit (CI passes the base commit)")
    s = sub.add_parser("baseline")
    s.add_argument("--platform", required=True)
    s = sub.add_parser("doc-counts")
    s.add_argument("--ref")
    args = ap.parse_args()
    os.chdir(repo_root())
    return {"check": cmd_check, "impacted": cmd_impacted, "trx": cmd_trx, "baseline": cmd_baseline, "doc-counts": cmd_doc_counts}[args.cmd](args)


if __name__ == "__main__":
    sys.exit(main())
