#!/usr/bin/env python3
"""HWiNFO 8.61-6135 Beta 한국어 실측(2026-12-05·07, Ryzen 7 9800X3D PC, Codex 대조)에서 만든 비식별 회귀 픽스처와 변형.

출처(실측 증거 묶음):
  - 12-05 sensor-map.json: 대상 리딩의 SDB 경로(영어)와 read 경로(한국어), type 키, 단위 / rest-samples.jsonl: 원응답 140개의 값
  - 12-05 initial-diagnosis.json: CPU 그룹 순서 [기본 그룹, ": Enhanced" 그룹]
  - 12-07 sdb-types.json: 대상 리딩의 SDB type 키·eType·단위(Tctl 1/1/°C, 패키지 전력 5/5/W, PPT 5/5/W, 디스크 온도 1/1/°C)
  - 12-07 alias-cases.json: 형식이 깨진 메타데이터·SATA 혼입 재현 사례(입력은 이름과 결과로 다시 구성)
실측에서 확인한 것만 이름으로 씁니다. 드라이브 모델명은 버스를 짐작할 수 없는 "SSD A 4TB"/"SSD B 1TB"로 바꿨습니다(비식별,
실측의 두 번째 NVMe도 모델명에 NVMe가 없었음). 드라이브 문자는 실측 그대로 C:·G:. 기본 CPU 그룹의 실제 리딩 목록은 증거에 없어
대상이 아닌 자리표시 리딩 하나("Core Clocks (avg)")만 둡니다. WireView 그룹은 실측 때 서버 필터로 뺐으므로 없습니다.

Windows 장치 목록(<이름>_drives_v1.json)은 IRON이 Windows에서 읽는 물리 디스크 목록과 같은 모양입니다(번호, 모델, 이름, 일련번호,
STORAGE_BUS_TYPE 값, 드라이브 문자). 일련번호는 가짜 값입니다. 목록이 없는 변형은 장치 목록 없이 매핑합니다.

  python -I tools/make_real_fixtures.py          # tests/fixtures/real_*·type_*·bus_* 생성(같으면 그대로)
  python -I tools/make_real_fixtures.py --check  # 다시 만들면 달라지는지 확인(달라지면 exit 1)
"""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "tests" / "fixtures"
NOTICE = ("REAL-DERIVED FIXTURE — HWiNFO 8.61-6135 Beta 한국어 실측(2026-12-05·07)의 대상 리딩만 옮긴 비식별 픽스처. "
          "드라이브 이름·일련번호는 바꿨고 기본 CPU 그룹의 리딩은 자리표시입니다.")
RS, TS, RE = 1796470929195.7, 1796470929368.735, 1796470929370.469
ABSENT = object()  # SDB에 eType 없음

CPU = "CPU [#0]: AMD Ryzen 7 9800X3D"
CPU_E = CPU + ": Enhanced"
SSD_A = "S.M.A.R.T.: SSD A 4TB [C:]"
SSD_B = "S.M.A.R.T.: SSD B 1TB [G:]"
NVME, SATA, USB, RAID, UNKNOWN, SCSI = 17, 11, 7, 8, 0, 1  # Windows STORAGE_BUS_TYPE


def R(sensor, sdb, read, t, unit, value, read_type=None, sdb_type=None, etype=None):
    """한 리딩. t: type 키(read·SDB 같음, '' = type 단계 없음). read_type/sdb_type로 따로, etype로 SDB eType을 바꿈."""
    rt = t if read_type is None else read_type
    st = t if sdb_type is None else sdb_type
    if etype is None:
        etype = int(st) if st != "" else ABSENT
    return {"sensor": sensor, "sdb": sdb, "read": read, "rt": rt, "st": st, "unit": unit, "value": value, "etype": etype}


# 12-05 원응답 첫 표본의 값(rest-samples.jsonl id 0..8)
REAL = [
    R(CPU, "Core Clocks (avg)", "Core Clocks (avg)", "6", "MHz", "4,712.5"),  # 자리표시(실측 목록 없음)
    R(CPU_E, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "42.9"),
    R(CPU_E, "CPU Package Power", "CPU 패키지 전력 소비", "5", "W", "29.998"),
    R(CPU_E, "CPU PPT", "CPU PPT", "5", "W", "30.108"),
    R(SSD_A, "Drive Temperature", "디스크 온도", "1", "°C", "43"),
    R(SSD_A, "Drive Temperature 2", "디스크 온도 2", "1", "°C", "51"),
    R(SSD_A, "Drive Temperature 3", "디스크 온도 3", "1", "°C", "43"),
    R(SSD_B, "Drive Temperature", "디스크 온도", "1", "°C", "38"),
    R(SSD_B, "Drive Temperature 2", "디스크 온도 2", "1", "°C", "38"),
    R(SSD_B, "Drive Temperature 3", "디스크 온도 3", "1", "°C", "46"),
]


def disk(number, model, bus, letters, serial=None, friendly=None):
    return {"number": number, "model": model, "friendlyName": friendly if friendly is not None else model,
            "serial": serial if serial is not None else f"FAKE-SN-{number}", "busType": bus, "letters": letters}


DISKS = [disk(0, "SSD A 4TB", NVME, ["C"]), disk(1, "SSD B 1TB", NVME, ["G"])]


def build(rows, group_order=None):
    sdb = {"_notice": NOTICE, "Version": 1}
    read = {"_notice": NOTICE, "Version": 1, "Timestamp RS ms": RS, "Timestamp ms": TS, "Timestamp RE ms": RE}
    sensors = []
    for r in rows:
        if r["sensor"] not in sensors:
            sensors.append(r["sensor"])
    if group_order:
        sensors = [s for s in group_order if s in sensors] + [s for s in sensors if s not in group_order]
    for s in sensors:
        sdb[s] = {}
        read[s] = {}
        for r in rows:
            if r["sensor"] != s:
                continue
            meta = {"hide": 0, "monitoring": 1, "logging": 1, "Unit": r["unit"], "Tooltip": r["sdb"],
                    "tSensorLocation": {}, "tReadingLocation": {}, "tReadingType": {"eTypeUnion": 0}}
            if r["etype"] is not ABSENT:
                meta["tReadingType"] = {"eType": r["etype"], "eTypeUnion": 0}
            if r["st"] == "":
                sdb[s][r["sdb"]] = meta  # type 단계 없음(명세 위반 입력)
            else:
                sdb[s].setdefault(r["sdb"], {})[r["st"]] = meta
            if r["value"] is not None:
                if r["rt"] == "":
                    read[s][r["read"]] = {"Value": r["value"]}
                else:
                    read[s].setdefault(r["read"], {})[r["rt"]] = {"Value": r["value"]}
    return read, sdb


def replace(rows, sensor, sdb_name, **kw):
    out = []
    for r in rows:
        if r["sensor"] == sensor and r["sdb"] == sdb_name:
            if kw.get("drop"):
                continue
            r = dict(r)
            for k, v in kw.items():
                r[k] = v
        out.append(r)
    return out


def drive(sensor, temp, temp2=None):
    rows = [R(sensor, "Drive Temperature", "디스크 온도", "1", "°C", temp)]
    if temp2 is not None:
        rows.append(R(sensor, "Drive Temperature 2", "디스크 온도 2", "1", "°C", temp2))
    return rows


def variants():
    """이름 → (rows, group_order, drives). drives: None = 장치 목록 없이, dict = 그 목록."""
    v = {}
    inv = {"disks": DISKS}
    cpu_rows = REAL[:4]
    v["real_ko"] = (REAL, None, inv)
    # Enhanced 그룹이 먼저 오는 순서
    v["real_ko_enhanced_first"] = (REAL, [CPU_E, CPU, SSD_A, SSD_B], inv)
    # 영어 HWiNFO: read 이름 = SDB 이름
    v["real_en"] = ([dict(r, read=r["sdb"]) for r in REAL], None, inv)
    # 두 번째 CPU 소켓: 값이 달라도 CPU [#0]만 쓰고 섞지 않음
    cpu1, cpu1e = "CPU [#1]: AMD Ryzen 7 9800X3D", "CPU [#1]: AMD Ryzen 7 9800X3D: Enhanced"
    second = [R(cpu1, "Core Clocks (avg)", "Core Clocks (avg)", "6", "MHz", "4,700.0"),
              R(cpu1e, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "61.0"),
              R(cpu1e, "CPU Package Power", "CPU 패키지 전력 소비", "5", "W", "90.0")]
    v["real_ko_two_cpus"] = (cpu_rows + second + REAL[4:], None, inv)
    # CPU [#0]에 대상 리딩이 없고 CPU [#1]에만 있음: 다른 소켓 값을 빌려 쓰지 않음(N/A)
    v["real_ko_cpu0_missing"] = ([REAL[0]] + second + REAL[4:], None, inv)
    # 같은 물리 CPU의 두 그룹에 같은 이름의 Tctl이 다른 값으로: 모호 → N/A
    v["real_ko_duplicate_tctl"] = (REAL[:1] + [R(CPU, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "47.5")] + REAL[1:], None, inv)
    # 같은 값의 중복은 같은 측정으로 보고 채택
    v["real_ko_duplicate_same"] = (REAL[:1] + [R(CPU, "CPU (Tctl/Tdie)", "CPU (Tctl/Tdie)", "1", "°C", "42.9")] + REAL[1:], None, inv)
    # 단위 불일치(alias-cases wrongUnit): 패키지 전력 SDB 단위 V, 드라이브 A 기본 온도 단위 % → 해당 값 N/A, 드라이브 B만 남음
    mism = replace(REAL, CPU_E, "CPU Package Power", unit="V")
    v["real_ko_unit_mismatch"] = (replace(mism, SSD_A, "Drive Temperature", unit="%"), None, inv)
    # 드라이브 B에 기본 온도가 없음(보조 온도만): 보조 온도를 기본으로 쓰지 않음 → 최대 기본 온도는 드라이브 A의 43
    v["real_ko_nvme_secondary_only"] = (replace(REAL, SSD_B, "Drive Temperature", value=None), None, inv)
    # 별칭 표에 없는 현지화 이름: SDB와 결합하지 못함 → N/A(추정하지 않음)
    v["real_ko_unknown_alias"] = (replace(REAL, CPU_E, "CPU Package Power", read="CPU 패키지 전력"), None, inv)

    # ---- 센서 타입 검증(12-07 alias-cases.json의 형식 깨짐 사례; 정확 이름(Tctl, 드라이브 A)과 별칭(패키지 전력)에 같은 검사) ----
    def typed(per):
        rows = REAL
        for (sensor, name), kw in per.items():
            rows = replace(rows, sensor, name, **kw)
        return rows
    tctl, pkg, dra = (CPU_E, "CPU (Tctl/Tdie)"), (CPU_E, "CPU Package Power"), (SSD_A, "Drive Temperature")
    # alias-cases missing: SDB eType 없음 → type 키로 판정(호환), 값 채택
    v["type_etype_missing"] = (typed({tctl: {"etype": ABSENT}, pkg: {"etype": ABSENT}, dra: {"etype": ABSENT}}), None, inv)
    # alias-cases mismatching: eType 숫자가 type 키와 다름 → N/A
    v["type_etype_mismatch"] = (typed({tctl: {"etype": 2}, pkg: {"etype": 4}, dra: {"etype": 2}}), None, inv)
    # alias-cases malformedStringEType: 문자열 eType → 형식 오류(누락과 구분) → N/A
    v["type_etype_string"] = (typed({tctl: {"etype": "1"}, pkg: {"etype": "5"}, dra: {"etype": "1"}}), None, inv)
    # 소수·null eType도 형식 오류
    v["type_etype_float_null"] = (typed({tctl: {"etype": 1.5}, pkg: {"etype": None}, dra: {"etype": True}}), None, inv)
    # alias-cases noTypeKey: read·SDB 모두 type 단계 없음(명세: type은 항상 트리 단계) → N/A
    v["type_no_type_key"] = (typed({tctl: {"rt": "", "st": "", "etype": ABSENT}, pkg: {"rt": "", "st": "", "etype": ABSENT},
                                      dra: {"rt": "", "st": "", "etype": ABSENT}}), None, inv)
    # alias-cases sameUnexpectedTypeKey: 양쪽 type 키가 기대와 다름(패키지 전력 4=CURRENT, 단위 W; eType 없음) → N/A
    v["type_unexpected_key"] = (typed({tctl: {"rt": "5", "st": "5", "etype": ABSENT}, pkg: {"rt": "4", "st": "4", "etype": ABSENT},
                                         dra: {"rt": "2", "st": "2", "etype": ABSENT}}), None, inv)
    # alias-cases sameUnexpectedTypeKeyAndEType: type 키와 eType이 같이 기대와 다름 → N/A
    v["type_unexpected_key_etype"] = (typed({tctl: {"rt": "2", "st": "2", "etype": 2}, pkg: {"rt": "4", "st": "4", "etype": 4},
                                               dra: {"rt": "5", "st": "5", "etype": 5}}), None, inv)
    # alias-cases differentPathType: read와 SDB의 type 키가 다름 → SDB와 결합하지 못함 → N/A
    v["type_key_differs"] = (typed({tctl: {"st": "2", "etype": 2}, pkg: {"st": "4", "etype": 4}, dra: {"st": "2", "etype": 2}}), None, inv)

    # ---- 드라이브 버스(SATA 혼입 방지): S.M.A.R.T. 그룹은 Windows 물리 디스크(드라이브 문자·모델·일련번호)와 맞고 버스가 NVMe일 때만 ----
    sata = "S.M.A.R.T.: SATA SSD C 1TB [E:]"
    # alias-cases mixedBusDriveMaximum: NVMe 43 + SATA 65 → 43
    v["bus_nvme_sata"] = (cpu_rows + drive(SSD_A, "43") + drive(sata, "65"), None,
                          {"disks": [DISKS[0], disk(2, "SATA SSD C 1TB", SATA, ["E"])]})
    # SATA만 → NVMe N/A
    v["bus_sata_only"] = (cpu_rows + drive(sata, "65"), None, {"disks": [disk(2, "SATA SSD C 1TB", SATA, ["E"])]})
    # 장치 목록 없음(목록을 못 받은 경로): 버스를 확인할 수 없어 NVMe N/A
    v["bus_no_inventory"] = (REAL, None, None)
    # 장치 목록을 읽지 못함
    v["bus_inventory_error"] = (REAL, None, {"disks": [], "error": "장치 열기 실패(시험)"})
    # 같은 모델 두 대: 드라이브 문자로 구분 — 내부 NVMe [C:] 43, 같은 모델의 USB 외장 [F:] 60 → 43
    v["bus_same_model_letters"] = (cpu_rows + drive("S.M.A.R.T.: SSD A 4TB [C:]", "43") + drive("S.M.A.R.T.: SSD A 4TB [F:]", "60"), None,
                                   {"disks": [DISKS[0], disk(3, "SSD A 4TB", USB, ["F"])]})
    # 같은 모델 두 대에 드라이브 문자 없는 그룹: 어느 디스크인지 모름 → 분류하지 않음(값이 없어도 추정하지 않음)
    v["bus_same_model_no_letter"] = (cpu_rows + drive("S.M.A.R.T.: SSD A 4TB", "43"), None,
                                     {"disks": [DISKS[0], disk(3, "SSD A 4TB", NVME, [])]})
    # 같은 모델 두 대, 그룹 이름의 괄호가 한 디스크의 일련번호와 같음 → 그 디스크(USB)로 확인 → NVMe 아님
    v["bus_same_model_serial"] = (cpu_rows + drive("S.M.A.R.T.: SSD A 4TB [C:]", "43") + drive("S.M.A.R.T.: SSD A 4TB (FAKE-SN-3)", "60"), None,
                                  {"disks": [DISKS[0], disk(3, "SSD A 4TB", USB, [])]})
    # 드라이브 문자 없는 NVMe(모델이 유일): 모델로 확인 → 47이 최대
    v["bus_no_letter"] = (cpu_rows + drive(SSD_A, "43") + drive("S.M.A.R.T.: SSD D 2TB", "47"), None,
                          {"disks": [DISKS[0], disk(4, "SSD D 2TB", NVME, [])]})
    # 파티션 여러 개(드라이브 문자 C:, E: 한 디스크) + SATA [D:] 65 → 43
    v["bus_multi_partition"] = (cpu_rows + drive("S.M.A.R.T.: SSD A 4TB [C:, E:]", "43") + drive("S.M.A.R.T.: SATA SSD C 1TB [D:]", "65"), None,
                                {"disks": [disk(0, "SSD A 4TB", NVME, ["C", "E", "F"]), disk(2, "SATA SSD C 1TB", SATA, ["D"])]})
    # USB·RAID·버스 미확인·SCSI는 NVMe로 세지 않음 → 내부 NVMe 43만
    v["bus_usb_raid_unknown"] = (cpu_rows + drive(SSD_A, "43") + drive("S.M.A.R.T.: USB SSD U [F:]", "55") + drive("S.M.A.R.T.: SSD R 2TB [H:]", "70")
                                 + drive("S.M.A.R.T.: SSD X 1TB [I:]", "72") + drive("S.M.A.R.T.: SSD S 1TB [J:]", "74"), None,
                                 {"disks": [DISKS[0], disk(5, "USB SSD U", USB, ["F"]), disk(6, "SSD R 2TB", RAID, ["H"]),
                                            disk(7, "SSD X 1TB", UNKNOWN, ["I"]), disk(8, "SSD S 1TB", SCSI, ["J"])]})
    # 드라이브 문자는 디스크와 맞는데 모델명이 다름 → 확인 실패, 분류하지 않음
    v["bus_letter_model_mismatch"] = (cpu_rows + drive(SSD_A, "43"), None, {"disks": [disk(0, "Other SSD 4TB", NVME, ["C"])]})
    # 한 드라이브 문자가 디스크 두 개에 걸침(스팬 볼륨) → 모호
    v["bus_letters_span"] = (cpu_rows + drive("S.M.A.R.T.: SSD A 4TB [E:]", "43"), None,
                             {"disks": [disk(0, "SSD A 4TB", NVME, ["E"]), disk(1, "SSD B 1TB", NVME, ["E"])]})
    # Windows 이름이 잘림(SCSI 변환 제품명 16자): 드라이브 문자가 있는 그룹은 앞부분 일치로 확인(43), 문자 없는 그룹은 확인하지 않음(60 제외)
    v["bus_truncated_name"] = (cpu_rows + drive("S.M.A.R.T.: Example SSD 990 PRO 2TB [C:]", "43") + drive("S.M.A.R.T.: Example SSD 870 QVO 4TB", "60"), None,
                               {"disks": [disk(0, "Example SSD 990 ", NVME, ["C"], friendly=""), disk(2, "Example SSD 870 ", NVME, [], friendly="")]})
    # NVMe 세 대, 보조 온도가 더 높음: 기본 온도 최대 45
    v["bus_three_nvme"] = (cpu_rows + drive(SSD_A, "43", "51") + drive(SSD_B, "38", "46") + drive("S.M.A.R.T.: SSD F 2TB [F:]", "45", "70"), None,
                           {"disks": DISKS + [disk(9, "SSD F 2TB", NVME, ["F"])]})
    return v


def replay():
    """12-05 원응답 140개(rest-samples.jsonl)의 값을 real_ko 구조에 넣은 프레임 목록(시각과 값만, 비식별)."""
    src = ROOT / "tests" / "fixtures" / "real_ko_replay_source.jsonl"
    frames = []
    for line in src.read_text(encoding="utf-8").splitlines():
        s = json.loads(line)
        rows = [dict(r, value=s["values"][str(i - 1)]) if i > 0 else r for i, r in enumerate(REAL)]
        read, _ = build(rows)
        read["Timestamp RS ms"], read["Timestamp ms"], read["Timestamp RE ms"] = s["rs"], s["ts"], s["re"]
        frames.append({"raw": {k: s["values"][k] for k in ("0", "1", "3", "6")}, "read": read})
    return frames


def main():
    check = "--check" in sys.argv
    stale = []
    manifest = {"_notice": NOTICE, "frames": []}
    outputs = {}
    for name, (rows, order, inv) in variants().items():
        read, sdb = build(rows, order)
        outputs[f"{name}_read_v1.json"] = read
        outputs[f"{name}_sdb_v1.json"] = sdb
        entry = {"name": name, "read": f"{name}_read_v1.json", "sdb": f"{name}_sdb_v1.json", "drives": None}
        if inv is not None:
            outputs[f"{name}_drives_v1.json"] = dict({"_notice": NOTICE, "error": None}, **inv)
            entry["drives"] = f"{name}_drives_v1.json"
        manifest["frames"].append(entry)
    _, sdb = build(REAL)
    outputs["real_ko_replay_v1.json"] = {"_notice": NOTICE + " 12-05 원응답 140개(시각·값)를 재생.", "sdb": sdb,
                                         "drives": dict({"_notice": NOTICE, "error": None}, disks=DISKS), "frames": replay()}
    outputs["real_manifest_v1.json"] = manifest
    for fname, doc in outputs.items():
        p = OUT / fname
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
