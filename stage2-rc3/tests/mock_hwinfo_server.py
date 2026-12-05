#!/usr/bin/env python3
"""시험용 모의 HWiNFO REST 서버 (SYNTHETIC). 127.0.0.1 에만 바인딩한다.

공식 문서의 GET 세 개만 흉내 낸다: /api/ping, /api/sensors/read, /api/sensors/sdb.
read 의 타임스탬프는 2초마다 증가(HWiNFO 갱신 주기 흉내). 응답에는 SYNTHETIC 표시(_notice)가 있어
수집기가 출처를 SYNTHETIC 으로 기록해야 한다. 받은 요청(메서드·경로)은 --log 파일에 남긴다.

  python -I tests/mock_hwinfo_server.py --port 18764 --fixtures tests/fixtures --log /tmp/req.log

조합 장애(재감사 IRON-01, CI 필수 시나리오): --freeze-after-s 와 함께 --fail-every(503) · --bad-json-every(잘린 JSON) ·
--drop-every(응답 없이 연결 끊기) · --disorder-every(RS ≤ TS ≤ RE 위반) · --back-once-at-s(한 번만 과거 시각) ·
--restart-at-s(과거 시각에서 새로 증가하는 시계 = HWiNFO 재시작) 를 섞어 쓸 수 있다. 시나리오는 시간 기준이라
요청 주기와 무관하다. --no-wireview 는 SDB·read 에서 WireView 센서를 뺀다(일반 합성 시험이 실행 중인 WireView 앱과
무관하게 동작하도록, IRON-11).
"""
import re
import argparse
import json
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--fixtures", required=True)
    ap.add_argument("--log", required=True)
    ap.add_argument("--freeze-after-s", type=float, default=0, help="이 시간 뒤 타임스탬프 정지(STALE 시험)")
    ap.add_argument("--fail-every", type=int, default=0, help="read N번마다 503 일반 텍스트(공식 문서의 오류 형식)")
    ap.add_argument("--bad-json-every", type=int, default=0, help="read N번마다 잘린 JSON")
    ap.add_argument("--sdb-version", type=int, default=1, help="SDB Version 값(불일치 시험)")
    ap.add_argument("--drop-every", type=int, default=0, help="read N번마다 응답 없이 연결을 끊음(연결 단절)")
    ap.add_argument("--disorder-every", type=int, default=0, help="read N번마다 Timestamp ms 가 RE 보다 뒤(순서 역행 프레임)")
    ap.add_argument("--back-once-at-s", type=float, default=0, help="이 시각 뒤 첫 read 한 번만 4초 과거 시각(단일 역행, 재시작 아님)")
    ap.add_argument("--restart-at-s", type=float, default=0, help="이 시각부터 1시간 과거에서 다시 증가하는 시계(HWiNFO 재시작)")
    ap.add_argument("--no-wireview", action="store_true", help="WireView 센서를 SDB·read 에서 제외")
    ap.add_argument("--fixture-name", default="synthetic_full", help="응답할 픽스처 이름(<이름>_read_v1.json·_sdb_v1.json), 예: real_ko(한국어 실측 비식별)")
    a = ap.parse_args()
    counter = {"read": 0}
    fx = Path(a.fixtures)
    read = json.loads((fx / f"{a.fixture_name}_read_v1.json").read_text(encoding="utf-8"))
    sdb_text = (fx / f"{a.fixture_name}_sdb_v1.json").read_text(encoding="utf-8")
    if a.no_wireview:
        wv = re.compile(r"(?i)wireview")
        read = {k: v for k, v in read.items() if not wv.search(k)}
        sdb = json.loads(sdb_text)
        sdb_text = json.dumps({k: v for k, v in sdb.items() if not wv.search(k)}, ensure_ascii=False, indent=1)
    back = {"done": False}
    start = time.time() * 1000.0
    log = open(a.log, "a", encoding="utf-8")

    class H(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def _send(self, code, body, ctype="application/json"):
            data = body.encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", ctype)  # charset 없음: 수집기가 UTF-8로 직접 해석하는지 확인
            self.send_header("Access-Control-Allow-Origin", "*")  # 공식 문서: CORS *, 사전 요청 없음
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def _log(self):
            log.write(f"{self.command} {self.path}\n")
            log.flush()

        def do_GET(self):
            self._log()
            now = time.time() * 1000.0
            if self.path == "/api/ping":
                return self._send(200, json.dumps({"pong": True, "t": now}))
            if self.path == "/api/sensors/sdb":
                if a.sdb_version != 1:
                    d = json.loads(sdb_text)
                    d["Version"] = a.sdb_version
                    return self._send(200, json.dumps(d, ensure_ascii=False))
                return self._send(200, sdb_text)
            if self.path == "/api/sensors/read":
                counter["read"] += 1
                n = counter["read"]
                if a.fail_every and n % a.fail_every == 0:
                    return self._send(503, "Service Unavailable (synthetic)", "text/plain")
                if a.drop_every and n % a.drop_every == 0:
                    self.close_connection = True  # no status line: the client sees the connection end (ResponseEnded)
                    return None
                el = now - start
                if a.freeze_after_s and el > a.freeze_after_s * 1000:
                    el = a.freeze_after_s * 1000
                ts = start + (el // 2000) * 2000 + 5.0
                if a.restart_at_s and el >= a.restart_at_s * 1000:
                    # a restarted HWiNFO: its clock starts an hour behind and advances every 2 s again (frozen with el)
                    ts = start - 3_600_000 + ((el - a.restart_at_s * 1000) // 2000) * 2000 + 5.0
                elif a.back_once_at_s and el >= a.back_once_at_s * 1000 and not back["done"]:
                    back["done"] = True
                    ts -= 4000.0
                doc = dict(read)
                doc["Timestamp RS ms"] = ts - 110.0
                doc["Timestamp ms"] = ts
                doc["Timestamp RE ms"] = ts + 25.0
                if a.disorder_every and n % a.disorder_every == 0:
                    doc["Timestamp ms"] = ts + 500.0  # outside RS..RE: the RC3 rule drops it
                body = json.dumps(doc, ensure_ascii=False, indent=1)
                if a.bad_json_every and n % a.bad_json_every == 0:
                    body = body[: len(body) // 2]
                return self._send(200, body)
            return self._send(404, "Not found", "text/plain")

        def _deny(self):
            self._log()
            self._send(405, "Method not allowed", "text/plain")

        do_POST = do_PUT = do_DELETE = do_PATCH = _deny

    ThreadingHTTPServer(("127.0.0.1", a.port), H).serve_forever()


if __name__ == "__main__":
    main()
