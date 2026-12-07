#!/usr/bin/env python3
"""
IRON Stage 2 RC3 — 기준 일관성·교차 구현 일치·수집기 정책 테스트 (모두 SYNTHETIC 데이터, 실측 아님)

  python -I -m unittest discover -s tests -p "test_*.py" -v

도구가 없으면 해당 테스트는 건너뛴다(SKIP 사유를 출력): node, dotnet(.NET 10 SDK), pwsh/powershell.
Stage 1 기준 추출 비교는 저장소 경로를 IRON_STAGE1_SRC 환경 변수로 주면 실행한다.
"""
import glob
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
PY = [sys.executable, "-X", "utf8", "-I"]  # -I ignores PYTHONUTF8; keep tool output UTF-8 on Korean/ANSI Windows (IRON-11)
ENV = dict(os.environ, DOTNET_ROLL_FORWARD="Major", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")


def run(cmd, timeout=300, **kw):
    return subprocess.run(cmd, cwd=kw.pop("cwd", ROOT), capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout, env=kw.pop("env", ENV), **kw)


def find_pwsh():
    for c in ("pwsh", os.path.expanduser("~/.dotnet/tools/pwsh"), "powershell"):
        p = shutil.which(c) or (c if os.path.isfile(c) else None)
        if p:
            return p
    return None


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def read_text(path, encoding="utf-8"):
    with open(path, encoding=encoding) as f:
        return f.read()


def load(path):
    with open(path, encoding="utf-8-sig") as f:
        return json.load(f)


NODE = shutil.which("node")
DOTNET = shutil.which("dotnet")
PWSH = find_pwsh()
_POC = {}


def poc_dll():
    """PoC를 한 번만 빌드해 dll 경로를 돌려준다."""
    if "dll" not in _POC:
        out = os.path.join(tempfile.mkdtemp(prefix="iron_rc3_poc_"), "bin")
        # warnings fail the build itself: no check of MSBuild's English summary line, which a Korean (or any localized)
        # Windows prints in its own language ("경고 0개") — the cause of 4 false failures in the Windows audit (IRON-11)
        r = run([DOTNET, "build", os.path.join(ROOT, "poc", "HWiNfoRestPoC.csproj"), "-c", "Release", "-o", out, "-nologo",
                 "-p:TreatWarningsAsErrors=true", "-warnaserror"], timeout=600)
        if r.returncode != 0:
            raise AssertionError("PoC 빌드 실패(경고 포함):\n" + r.stdout[-3000:] + r.stderr[-2000:])
        _POC["dll"] = os.path.join(out, "HWiNfoRestPoC.dll")
    return _POC["dll"]


class ConfigConsistency(unittest.TestCase):
    def test_browser_config_matches_json(self):
        r = run(PY + ["tools/build_iron_config.py", "--check"])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_fixtures_are_reproducible(self):
        r = run(PY + ["tools/make_synthetic_fixtures.py", "--check"])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        r = run(PY + ["tools/make_real_fixtures.py", "--check"])  # 한국어 실측 비식별 픽스처와 변형
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_thresholds_are_stage1_values(self):
        th = load(os.path.join(ROOT, "config", "iron_stage1_thresholds.json"))
        self.assertEqual(th["gpuTemperatureC"], {"default": 72.0, "min": 55.0, "max": 95.0, "decimals": 0})
        self.assertEqual(th["wireViewPinCurrentA"], {"default": 7.0, "min": 4.0, "max": 9.0, "decimals": 1})
        self.assertEqual((th["pinApproachingShare"], th["pinLatchReadings"], th["pinScaleMaxA"]), (0.72, 3, 9.5))
        # RC2가 쓰던 Stage 1에 없는 값이 남아 있지 않아야 한다
        html = read_text(os.path.join(ROOT, "IRON_REMOTE_PROTOTYPE.html"))
        for stale in ("pinWarnAmp", "pinCritAmp", "imbalanceWarnPct", "connTempWarnC"):
            self.assertFalse(stale in html, f"HTML에 Stage 1에 없는 기준 이름 {stale} 이 남아 있음")

    @unittest.skipUnless(os.environ.get("IRON_STAGE1_SRC"), "IRON_STAGE1_SRC(Stage 1 소스 경로) 미지정")
    def test_thresholds_match_stage1_source(self):
        r = run(PY + ["tools/extract_stage1_thresholds.py", "--stage1-src", os.environ["IRON_STAGE1_SRC"]])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_collector_has_no_hardcoded_gate_numbers(self):
        ps = read_text(os.path.join(ROOT, "poc", "Collect-HWiNfoRest.ps1"), "utf-8-sig")
        for literal in ("300", "250", "6000", "99.0", "3.0", "600"):
            self.assertNotIn(" " + literal + " ", ps.replace(")", " ").replace("(", " "), f"수집기에 기준값 {literal} 이 직접 적혀 있음")
        with open(os.path.join(ROOT, "poc", "Collect-HWiNfoRest.ps1"), "rb") as f:
            self.assertTrue(f.read(3) == b"\xef\xbb\xbf", "Windows PowerShell 5.1용 UTF-8 BOM 필요")

    def test_relay_is_loopback_only(self):
        sys.path.insert(0, os.path.join(ROOT, "poc"))
        import hwinfo_relay_poc as relay
        with self.assertRaises(ValueError):
            relay.create_server("http://127.0.0.1:8764", "0.0.0.0", free_port(), "t", "x", ROOT)
        with self.assertRaises(ValueError):
            relay.create_server("http://192.168.0.10:8764", "127.0.0.1", free_port(), "t", "x", ROOT)
        with self.assertRaises(ValueError):
            relay.create_server("http://127.0.0.1:8080", "127.0.0.1", free_port(), "t", "x", ROOT)
        r = run(PY + ["poc/hwinfo_relay_poc.py", "--allow-lan", "--port", str(free_port())], timeout=30)
        self.assertEqual(r.returncode, 1)
        self.assertIn("--allow-lan", r.stderr)


@unittest.skipUnless(NODE, "node 없음")
class JsModel(unittest.TestCase):
    def test_node_unit_tests(self):
        r = run([NODE, "--test", "tests/js/model.test.js"])
        self.assertEqual(r.returncode, 0, r.stdout[-4000:] + r.stderr[-2000:])

    def test_expected_outputs_up_to_date(self):
        r = run([NODE, "tools/run_model.js", "--check"])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_runner_disk_fixture_counts_only_nvme_bus_disks(self):
        """CI의 러너 디스크 시험(tools/ci/Test-RealSensorMapping.ps1)이 쓰는 도구: 디스크 목록 → HWiNFO 픽스처 → JS 기대값.
        같은 모델의 SAS 가상 디스크 두 개(C:, D: — 드라이브 문자로 구분), 드라이브 문자 없는 NVMe, USB 디스크: NVMe 43만 센다."""
        d = tempfile.mkdtemp(prefix="iron_runner_fx_")
        disks = {"error": None, "disks": [
            {"number": 0, "model": "Virtual Disk", "friendlyName": "Msft Virtual Disk", "busType": 10, "letters": ["C"]},
            {"number": 1, "model": "Virtual Disk", "friendlyName": "Msft Virtual Disk", "busType": 10, "letters": ["D"]},
            {"number": 2, "model": "NVMe Direct Disk v2", "friendlyName": "NVMe Direct Disk", "busType": 17, "letters": []},
            {"number": 3, "model": "USB Disk", "friendlyName": "Generic USB Disk", "busType": 7, "letters": ["E"]}]}
        with open(os.path.join(d, "disks.json"), "w", encoding="utf-8") as f:
            json.dump(disks, f)
        r = run(PY + ["tools/make_runner_fixture.py", "--disks", os.path.join(d, "disks.json"), "--base",
                      os.path.join(ROOT, "tests", "fixtures", "real_ko"), "--out", d, "--name", "runner_disks"])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        groups = json.loads(r.stdout)
        self.assertEqual([g["baseC"] for g in groups], [65, 66, 43, 67])

        def evaluate(drives):
            args = [NODE, "tools/eval_frame.js", "--read", os.path.join(d, "runner_disks_read_v1.json"),
                    "--sdb", os.path.join(d, "runner_disks_sdb_v1.json")] + (["--drives", drives] if drives else [])
            e = run(args)
            self.assertEqual(e.returncode, 0, e.stdout + e.stderr)
            return json.loads(e.stdout)

        e = evaluate(os.path.join(d, "disks.json"))
        self.assertEqual((e["tctlC"], e["packagePowerW"], e["nvmeMaxC"]), (42.9, 30, 43))
        self.assertEqual(e["states"], {"tctl": "OK", "packagePower": "OK", "nvme": "OK"})
        self.assertEqual([x["class"] for x in e["drives"]], ["NOT_NVME", "NOT_NVME", "NVME", "UNCONFIRMED"])
        # 디스크 목록이 없으면(읽기 실패 등) 어떤 드라이브도 NVMe로 세지 않는다: 3847c29는 이 경우 75(보조 센서 제외 시 67)
        e = evaluate(None)
        self.assertEqual((e["nvmeMaxC"], e["states"]["nvme"]), (None, "BUS_UNCONFIRMED"))
        # NVMe가 없는 PC: 비어 있고 NOT_NVME(가상 디스크 둘만)
        with open(os.path.join(d, "sas.json"), "w", encoding="utf-8") as f:
            json.dump({"error": None, "disks": disks["disks"][:2]}, f)
        r = run(PY + ["tools/make_runner_fixture.py", "--disks", os.path.join(d, "sas.json"), "--base",
                      os.path.join(ROOT, "tests", "fixtures", "real_ko"), "--out", d, "--name", "runner_disks"])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        e = evaluate(os.path.join(d, "sas.json"))
        self.assertEqual((e["nvmeMaxC"], e["states"]["nvme"]), (None, "NOT_NVME"))


@unittest.skipUnless(DOTNET, "dotnet(.NET 10 SDK) 없음")
class DotnetPoc(unittest.TestCase):
    def test_selftest_matches_js_expected(self):
        out = tempfile.mkdtemp(prefix="iron_rc3_self_")
        r = run([DOTNET, poc_dll(), "selftest", "--root", ROOT, "--out", out])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        # 독립 비교(파이썬): .NET 출력 == JS 기대값
        for f in glob.glob(os.path.join(ROOT, "tests", "fixtures", "expected", "*.json")):
            self.assertEqual(load(os.path.join(out, os.path.basename(f))), load(f), os.path.basename(f))

    def test_synthetic_run_is_never_pass(self):
        d = tempfile.mkdtemp(prefix="iron_rc3_run_")
        shutil.copytree(os.path.join(ROOT, "tests", "fixtures", "run_synthetic"), d, dirs_exist_ok=True)
        r = run([DOTNET, poc_dll(), "analyze", d, "--root", ROOT])
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        rep = load(os.path.join(d, "gate_report.json"))
        for g in ("G1", "G2", "G3A"):
            self.assertEqual(rep[g]["verdict"], "UNVERIFIED", g)
        self.assertEqual(rep["G3B"]["verdict"], "NOT_RUN")
        self.assertTrue(rep["G2"]["criteriaMet"])
        g1 = {c["name"]: c for c in rep["G1"]["checks"]}
        self.assertEqual((g1["samples"]["value"], g1["successRatePct"]["value"], g1["rttP95Ms"]["value"]), (12, 91.67, 250))
        self.assertEqual(g1["hwinfoCpuOverheadPct"]["value"], 0.44)
        self.assertTrue(os.path.isfile(os.path.join(d, "sensor_inventory.csv")))

    def test_live_refuses_basalt_port_and_lan(self):
        d = tempfile.mkdtemp(prefix="iron_rc3_live_")
        for url in ("http://127.0.0.1:8080", "http://192.168.0.10:8764"):
            r = run([DOTNET, poc_dll(), "live", url, "3", d, "--root", ROOT], timeout=60)
            self.assertEqual(r.returncode, 1, url + r.stdout + r.stderr)


@unittest.skipUnless(PWSH, "pwsh/powershell 없음")
class Collector(unittest.TestCase):
    PS = os.path.join(ROOT, "poc", "Collect-HWiNfoRest.ps1")

    def ps(self, *args, timeout=180):
        return run([PWSH, "-NoProfile", "-File", self.PS, *args], timeout=timeout)

    def test_policy_refusals(self):
        out = tempfile.mkdtemp(prefix="iron_rc3_ps_")
        self.assertEqual(self.ps("-Mode", "Collect", "-BaseUrl", "http://127.0.0.1:8080", "-OutRoot", out).returncode, 1)
        self.assertEqual(self.ps("-Mode", "Collect", "-BaseUrl", "http://192.168.0.10:8764", "-OutRoot", out).returncode, 1)
        self.assertEqual(self.ps("-Mode", "Collect", "-Gate", "G3A", "-BaseUrl", f"http://127.0.0.1:{free_port()}", "-OutRoot", out).returncode, 1)
        self.assertEqual(os.listdir(out), [], "거부된 실행은 결과 폴더를 만들지 않아야 함")

    @unittest.skipUnless(DOTNET, "dotnet 없음")
    def test_analyze_matches_dotnet_on_synthetic_run(self):
        d = tempfile.mkdtemp(prefix="iron_rc3_run_")
        shutil.copytree(os.path.join(ROOT, "tests", "fixtures", "run_synthetic"), d, dirs_exist_ok=True)
        r = self.ps("-Mode", "Analyze", "-RunDir", d)
        self.assertEqual(r.returncode, 4, r.stdout + r.stderr)  # SYNTHETIC → UNVERIFIED
        run([DOTNET, poc_dll(), "analyze", d, "--root", ROOT])
        self.assertEqual(load(os.path.join(d, "g1_report.json")), load(os.path.join(d, "gate_report.json"))["G1"])

    @staticmethod
    def _as_hwinfo():
        """Windows: the collector refuses a port that a process other than HWiNFO owns (kept: IRON-11). The approved synthetic
        path runs the mock as a copy of python named HWiNFO64.exe (next to python.exe for its DLLs), as windows_ci_check.py does.
        None when that copy cannot be made (python in a read-only folder)."""
        base = os.path.join(sys.base_prefix, "python.exe")
        dst = os.path.join(os.path.dirname(base), "HWiNFO64.exe")
        try:
            if not os.path.exists(dst):
                shutil.copy2(base, dst)
            return dst
        except OSError:
            return None

    def _mock(self, log, as_hwinfo=True, extra=()):
        port = free_port()
        exe = PY
        if os.name == "nt" and as_hwinfo:
            fake = self._as_hwinfo()
            if fake is None:
                self.skipTest("HWiNFO64.exe 이름의 python 사본을 만들 수 없음(읽기 전용 위치)")
            exe = [fake, "-I"]
        p = subprocess.Popen(exe + [os.path.join(ROOT, "tests", "mock_hwinfo_server.py"), "--port", str(port), "--fixtures", os.path.join(ROOT, "tests", "fixtures"), "--log", log, *extra])
        for _ in range(50):
            try:
                socket.create_connection(("127.0.0.1", port), 0.2).close()
                break
            except OSError:
                time.sleep(0.1)
        self.addCleanup(lambda: (p.terminate(), p.wait(5)))
        return port

    def test_collect_against_mock_server(self):
        # the general synthetic path has no WireView sensor (--no-wireview): it runs whatever the PC runs, also with the
        # WireView app open (re-audit IRON-11: exit 5 on a Korean PC with WireView2). The conflict guard is tested below.
        tmp = tempfile.mkdtemp(prefix="iron_rc3_e2e_")
        log = os.path.join(tmp, "requests.log")
        port = self._mock(log, extra=("--no-wireview",))
        out = os.path.join(tmp, "results")
        r = self.ps("-Mode", "Collect", "-BaseUrl", f"http://127.0.0.1:{port}", "-Samples", "8", "-IntervalMs", "500", "-OutRoot", out)
        self.assertEqual(r.returncode, 4, r.stdout + r.stderr)
        runs = glob.glob(os.path.join(out, "run_G1_*"))
        self.assertEqual(len(runs), 1)
        d = runs[0]
        man = load(os.path.join(d, "run_manifest.json"))
        self.assertEqual(man["source"], "SYNTHETIC")
        with open(os.path.join(d, "samples_all.jsonl"), encoding="utf-8") as f:
            lines = [json.loads(x) for x in f if x.strip()]
        self.assertEqual(len(lines), 8)
        self.assertTrue(all(x["ok"] for x in lines))
        # 응답에 charset이 없어도 '°C'가 깨지지 않아야 한다(SDB 단위 매핑의 전제)
        self.assertIn('"Unit": "°C"', read_text(os.path.join(d, "sdb.json")))
        self.assertFalse(man["evidence"]["wireViewInSdb"], "일반 합성 시험의 SDB에 WireView가 없어야 함")
        with open(log, encoding="utf-8") as f:
            reqs = [x.split() for x in f if x.strip()]
        self.assertTrue(all(m == "GET" for m, _ in reqs), reqs)
        self.assertLessEqual({p for _, p in reqs}, {"/api/ping", "/api/sensors/sdb", "/api/sensors/read"})
        if DOTNET:
            run([DOTNET, poc_dll(), "analyze", d, "--root", ROOT])
            rep = load(os.path.join(d, "gate_report.json"))
            self.assertEqual(load(os.path.join(d, "g1_report.json")), rep["G1"])
            self.assertEqual(rep["G1"]["verdict"], "UNVERIFIED")
            self.assertTrue(rep["G2"]["criteriaMet"])

    @unittest.skipUnless(os.name == "nt", "포트 소유 프로세스 확인은 Windows(Get-NetTCPConnection)에서만")
    def test_port_owned_by_another_program_is_refused_on_windows(self):
        # the operational check stays: a port that python (not HWiNFO) owns is refused with exit 1 and nothing collected
        tmp = tempfile.mkdtemp(prefix="iron_rc3_owner_")
        port = self._mock(os.path.join(tmp, "requests.log"), as_hwinfo=False)
        out = os.path.join(tmp, "results")
        r = self.ps("-Mode", "Collect", "-BaseUrl", f"http://127.0.0.1:{port}", "-Samples", "3", "-IntervalMs", "500", "-OutRoot", out)
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("HWiNFO가 아닌 프로세스", r.stdout + r.stderr)
        self.assertEqual(glob.glob(os.path.join(out, "*", "samples_all.jsonl")), [])

    @staticmethod
    def _fake_wireview_client(tmp):
        """A running process named like the WireView app (gates.json wireViewClientProcessNames): sleep on Linux/macOS, a
        copy of python named WireView2.exe next to python.exe (its DLLs) on Windows. None when that copy cannot be made."""
        if os.name != "nt":
            fake = os.path.join(tmp, "WireView")
            shutil.copy(shutil.which("sleep"), fake)
            return subprocess.Popen([fake, "60"])
        base = os.path.join(sys.base_prefix, "python.exe")
        fake = os.path.join(os.path.dirname(base), "WireView2.exe")
        try:
            if not os.path.exists(fake):
                shutil.copy2(base, fake)
        except OSError:
            return None
        return subprocess.Popen([fake, "-I", "-c", "import time; time.sleep(60)"])

    def test_wireview_client_running_blocks_collection(self):
        # kept on every OS (re-audit IRON-11): HWiNFO reading the WireView + a WireView client running = no collection (exit 5)
        tmp = tempfile.mkdtemp(prefix="iron_rc3_wv_")
        proc = self._fake_wireview_client(tmp)
        if proc is None:
            self.skipTest("WireView2.exe 이름의 python 사본을 만들 수 없음(읽기 전용 위치)")
        self.addCleanup(lambda: (proc.kill(), proc.wait(5)))
        port = self._mock(os.path.join(tmp, "requests.log"))
        out = os.path.join(tmp, "results")
        r = self.ps("-Mode", "Collect", "-BaseUrl", f"http://127.0.0.1:{port}", "-Samples", "3", "-IntervalMs", "500", "-OutRoot", out)
        self.assertEqual(r.returncode, 5, r.stdout + r.stderr)
        self.assertIsNone(proc.poll(), "수집기는 다른 프로세스를 종료하면 안 됨")
        self.assertEqual(glob.glob(os.path.join(out, "*", "samples_all.jsonl")), [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
