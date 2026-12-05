#!/usr/bin/env python3
"""HWiNFO 8.61-6135 Beta 한국어 실측(2026-12-05, Ryzen 7 9800X3D PC, Codex 30초 대조)에서 만든 비식별 회귀 픽스처와 변형.

출처(실측 증거 묶음 IRON_HWiNFO_30초_실측_증거.zip):
  - sensor-map.json: 대상 리딩의 SDB 경로(영어)와 read 경로(한국어), type 키, 단위
  - rest-samples.jsonl 첫 표본: RS/TS/RE와 값
  - initial-diagnosis.json: CPU 그룹 순서 [기본 그룹, ": Enhanced" 그룹]
실측에서 확인한 것만 이름으로 씁니다. 드라이브 모델명은 "NVMe SSD A/B"로 바꿨습니다(비식별). 기본 CPU 그룹의
실제 리딩 목록은 증거에 없어, 대상이 아닌 자리표시 리딩 하나("Core Clocks (avg)", 양쪽 같은 이름)만 둡니다.
WireView 그룹은 실측 때 서버 필터로 뺐으므로 없습니다.

  python -I tools/make_real_fixtures.py          # tests/fixtures/real_*.json 생성(같으면 그대로)
  python -I tools/make_real_fixtures.py --check  # 다시 만들면 달라지는지 확인(달라지면 exit 1)
"""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "tests" / "fixtures"
NOTICE = ("REAL-DERIVED FIXTURE — HWiNFO 8.61-6135 Beta 한국어 실측(2026-12-05)의 대상 리딩만 옮긴 비식별 픽스처. "
          "드라이브 이름은 바꿨고 기본 CPU 그룹의 리딩은 자리표시입니다.")
RS, TS, RE = 1796470929195.7, 1796470929368.735, 1796470929370.469

CPU = "CPU [#0]: AMD Ryzen 7 9800X3D"
CPU_E = CPU + ": Enhanced"
SSD_A = "S.M.A.R.T.: NVMe SSD A [C:]"
SSD_B = "S.M.A.R.T.: NVMe SSD B [D:]"

# (센서, SDB 이름(영어), read 이름(한국어 실측), type 키, 단위, 값)
REAL = [
    (CPU, "Core Clocks (avg)", "Core Clocks (avg)", "6", "MHz", "4,712.5"),  # 자리표시(실측 목록 없음)
    (CPU_E, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "42.9"),
    (CPU_E, "CPU Package Power", "CPU 패키지 전력 소비", "5", "W", "29.998"),
    (CPU_E, "CPU PPT", "CPU PPT", "5", "W", "30.108"),
    (SSD_A, "Drive Temperature", "디스크 온도", "1", "°C", "43"),
    (SSD_A, "Drive Temperature 2", "디스크 온도 2", "1", "°C", "51"),
    (SSD_A, "Drive Temperature 3", "디스크 온도 3", "1", "°C", "43"),
    (SSD_B, "Drive Temperature", "디스크 온도", "1", "°C", "38"),
    (SSD_B, "Drive Temperature 2", "디스크 온도 2", "1", "°C", "38"),
    (SSD_B, "Drive Temperature 3", "디스크 온도 3", "1", "°C", "46"),
]


def build(rows, group_order=None):
    """rows: (sensor, sdbName, readName, type, sdbUnit, value). value None = SDB에만 있음."""
    sdb = {"_notice": NOTICE, "Version": 1}
    read = {"_notice": NOTICE, "Version": 1, "Timestamp RS ms": RS, "Timestamp ms": TS, "Timestamp RE ms": RE}
    sensors = []
    for r in rows:
        if r[0] not in sensors:
            sensors.append(r[0])
    if group_order:
        sensors = [s for s in group_order if s in sensors] + [s for s in sensors if s not in group_order]
    for s in sensors:
        sdb[s] = {}
        read[s] = {}
        for sensor, sdb_name, read_name, t, unit, value in rows:
            if sensor != s:
                continue
            sdb[s][sdb_name] = {t: {"hide": 0, "monitoring": 1, "logging": 1, "Unit": unit, "Tooltip": sdb_name,
                                    "tSensorLocation": {}, "tReadingLocation": {}, "tReadingType": {"eType": int(t), "eTypeUnion": 0}}}
            if value is not None:
                read[s].setdefault(read_name, {})[t] = {"Value": value}
    return read, sdb


def replace(rows, sensor, sdb_name, **kw):
    out = []
    for r in rows:
        if r[0] == sensor and r[1] == sdb_name:
            r = (kw.get("sensor", r[0]), kw.get("sdb", r[1]), kw.get("read", r[2]), r[3], kw.get("unit", r[4]), kw.get("value", r[5]))
            if kw.get("drop"):
                continue
        out.append(r)
    return out


def variants():
    v = {}
    v["real_ko"] = build(REAL)
    # Enhanced 그룹이 먼저 오는 순서
    v["real_ko_enhanced_first"] = build(REAL, group_order=[CPU_E, CPU, SSD_A, SSD_B])
    # 영어 HWiNFO: read 이름 = SDB 이름
    v["real_en"] = build([(s, n, n, t, u, val) for s, n, _, t, u, val in REAL])
    # 두 번째 CPU 소켓: 값이 달라도 CPU [#0]만 쓰고 섞지 않음
    cpu1, cpu1e = "CPU [#1]: AMD Ryzen 7 9800X3D", "CPU [#1]: AMD Ryzen 7 9800X3D: Enhanced"
    second = [(cpu1, "Core Clocks (avg)", "Core Clocks (avg)", "6", "MHz", "4,700.0"),
              (cpu1e, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "61.0"),
              (cpu1e, "CPU Package Power", "CPU 패키지 전력 소비", "5", "W", "90.0")]
    v["real_ko_two_cpus"] = build(REAL[:4] + second + REAL[4:])
    # CPU [#0]에 대상 리딩이 없고 CPU [#1]에만 있음: 다른 소켓 값을 빌려 쓰지 않음(N/A)
    v["real_ko_cpu0_missing"] = build([REAL[0]] + second + REAL[4:])
    # 같은 물리 CPU의 두 그룹에 같은 이름의 Tctl이 다른 값으로: 모호 → N/A
    dup = [(CPU, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "47.5")]
    v["real_ko_duplicate_tctl"] = build(REAL[:1] + dup + REAL[1:])
    # 같은 값의 중복은 같은 측정으로 보고 채택
    same = [(CPU, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "42.9")]
    v["real_ko_duplicate_same"] = build(REAL[:1] + same + REAL[1:])
    # 단위 불일치: 패키지 전력 SDB 단위가 V, 드라이브 A 기본 온도 단위가 % → 해당 값 N/A, 드라이브 B만 남음
    mism = replace(REAL, CPU_E, "CPU Package Power", unit="V")
    mism = replace(mism, SSD_A, "Drive Temperature", unit="%")
    v["real_ko_unit_mismatch"] = build(mism)
    # 드라이브 B에 기본 온도가 없음(보조 온도만): 보조 온도를 기본으로 쓰지 않음 → 최대 기본 온도는 드라이브 A의 43
    v["real_ko_nvme_secondary_only"] = build(replace(REAL, SSD_B, "Drive Temperature", value=None))
    # 별칭 표에 없는 현지화 이름: SDB와 결합하지 못함 → N/A(추정하지 않음)
    v["real_ko_unknown_alias"] = build(replace(REAL, CPU_E, "CPU Package Power", read="CPU 패키지 전력"))
    return v


def main():
    check = "--check" in sys.argv
    stale = []
    for name, (read, sdb) in variants().items():
        for kind, doc in (("read", read), ("sdb", sdb)):
            p = OUT / f"{name}_{kind}_v1.json"
            text = json.dumps(doc, ensure_ascii=False, indent=1) + "\n"
            old = p.read_text(encoding="utf-8") if p.exists() else None
            if old != text:
                stale.append(p.name)
                if not check:
                    p.write_text(text, encoding="utf-8", newline="\n")
    print(("다름: " if check else "갱신: ") + (", ".join(stale) if stale else "없음"))
    sys.exit(1 if check and stale else 0)


if __name__ == "__main__":
    main()
