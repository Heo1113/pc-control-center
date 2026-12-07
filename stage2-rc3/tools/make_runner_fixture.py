#!/usr/bin/env python3
"""러너(또는 아무 PC)의 실제 Windows 디스크 목록으로 HWiNFO 응답 픽스처를 만든다 — SATA·가상 디스크가 NVMe 최대 기본 온도에 섞이지 않는지,
IRON의 Windows 디스크 목록 공급(Iron.Stage2 DiskInventoryReader)까지 실제 장치로 끝에서 끝까지 본다.

  python -I make_runner_fixture.py --disks disks.json --base <fixtures>/real_ko --out <dir> --name runner_disks

disks.json: tools/ci/Get-WindowsDiskList.ps1의 출력({error, disks:[{number, model, friendlyName, busType, letters}]}, 일련번호 없음).
real_ko의 CPU 그룹은 그대로 두고 S.M.A.R.T. 그룹만 디스크마다 하나씩 다시 만든다. 이름은 HWiNFO 형식 "S.M.A.R.T.: <이름> [C:, D:]"
(이름 = Windows 장치 이름, 드라이브 문자가 없으면 괄호 없이). 기본 온도는 버스 NVMe(17) 디스크가 43, 41, 40…, 그 밖의 디스크가 65, 66…
(어느 NVMe보다 높게), 보조 센서(디스크 온도 2·3)는 모두 75·74 — 보조 센서나 NVMe가 아닌 디스크가 섞이면 최대값이 43을 넘는다.
"""
import argparse
import copy
import json
from pathlib import Path


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--disks", required=True)
    ap.add_argument("--base", required=True, help="<fixtures>/real_ko (…_read_v1.json·_sdb_v1.json)")
    ap.add_argument("--out", required=True)
    ap.add_argument("--name", default="runner_disks")
    a = ap.parse_args()
    inv = json.loads(Path(a.disks).read_text(encoding="utf-8-sig"))
    read = json.loads(Path(a.base + "_read_v1.json").read_text(encoding="utf-8"))
    sdb = json.loads(Path(a.base + "_sdb_v1.json").read_text(encoding="utf-8"))
    tmpl_r = next(v for k, v in read.items() if k.startswith("S.M.A.R.T."))
    tmpl_s = next(v for k, v in sdb.items() if k.startswith("S.M.A.R.T."))
    for doc in (read, sdb):
        for k in [k for k in doc if k.startswith("S.M.A.R.T.")]:
            del doc[k]
    nvme_t, other_t, rows = iter([43, 41, 40, 39, 38, 37, 36, 35]), iter(range(65, 99)), []
    for d in inv.get("disks") or []:
        name = (d.get("friendlyName") or d.get("model") or "").strip()
        if not name:
            continue
        letters = d.get("letters") or []
        group = "S.M.A.R.T.: " + name + (" [" + ", ".join(x + ":" for x in letters) + "]" if letters else "")
        if group in read:
            continue  # the same name twice without letters: HWiNFO would number them; skip the copy (ambiguous anyway)
        base = next(nvme_t) if d.get("busType") == 17 else next(other_t)
        g = copy.deepcopy(tmpl_r)
        for i, k in enumerate(g):
            g[k]["1"]["Value"] = str(base if i == 0 else 76 - i)
        read[group], sdb[group] = g, copy.deepcopy(tmpl_s)
        rows.append({"group": group, "disk": d.get("number"), "busType": d.get("busType"), "baseC": base})
    note = "RUNNER FIXTURE — real_ko의 CPU 리딩 + 이 PC의 Windows 디스크 목록으로 만든 S.M.A.R.T. 그룹(make_runner_fixture.py)"
    read["_notice"] = sdb["_notice"] = note
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    (out / f"{a.name}_read_v1.json").write_text(json.dumps(read, ensure_ascii=False, indent=1), encoding="utf-8")
    (out / f"{a.name}_sdb_v1.json").write_text(json.dumps(sdb, ensure_ascii=False, indent=1), encoding="utf-8")
    (out / f"{a.name}_drives_v1.json").write_text(json.dumps(inv, ensure_ascii=False, indent=1), encoding="utf-8")
    print(json.dumps(rows, ensure_ascii=False))


if __name__ == "__main__":
    main()
