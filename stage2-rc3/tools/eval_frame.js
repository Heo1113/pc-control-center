#!/usr/bin/env node
/*
 * 한 HWiNFO 응답(read·SDB)과 Windows 디스크 목록을 공유 모델(assets/iron-model.js)에 돌려, IRON이 보일 세 값과 매핑 상태를 JSON으로 낸다.
 * CI가 러너의 실제 디스크 목록(CIM, tools/ci/Get-WindowsDiskList.ps1)으로 기대값을 만들 때 쓴다: C# 운영 구현(Iron.App --probe-real)이
 * 같은 결과를 내야 한다(참조 구현 = JS, 장치 목록 공급 = 각자: CI는 CIM, IRON은 Windows 저장소 질의).
 *   node tools/eval_frame.js --read <read.json> --sdb <sdb.json> [--drives <drives.json>]
 * NVMe 집계 상태는 Iron.Stage2 HwInfoRestSource.MappingOf와 같은 규칙: 확인된 NVMe 중 OK가 있으면 OK, 확인된 NVMe가 있으나 OK가 없으면 그 첫
 * 드라이브의 상태, 확인된 NVMe가 없으면 BUS_UNCONFIRMED(확인 못 한 드라이브가 하나라도 있을 때) 또는 NOT_NVME, 드라이브 그룹이 없으면 NO_CANDIDATE.
 */
'use strict';
const fs = require('fs');
const path = require('path');
const ROOT = path.resolve(__dirname, '..');
const M = require(path.join(ROOT, 'assets', 'iron-model.js'));
const loadAbs = (p) => JSON.parse(fs.readFileSync(p, 'utf8').replace(/^﻿/, ''));
const load = (p) => loadAbs(path.join(ROOT, p));

function evaluate(read, sdb, drives) {
  const opts = { source: 'LIVE', rules: load('config/mapping_rules.json'), thresholds: load('config/iron_stage1_thresholds.json') };
  if (drives) opts.drives = drives;
  const m = M.mapFrame(M.parseRead(read), M.parseSdb(sdb), opts);
  const temps = m.nvme.map((x) => x.temp).filter((x) => x !== null);
  const items = m.mapping.items;
  const one = (k) => { const xs = items.filter((i) => i.item === k); return xs.length === 1 ? xs[0].state : xs.length ? 'AMBIGUOUS' : 'NO_CANDIDATE'; };
  const drv = items.filter((i) => i.item === 'nvme.temp');
  const confirmed = drv.filter((i) => i.state !== 'NOT_NVME' && i.state !== 'BUS_UNCONFIRMED');
  const nvmeState = !drv.length ? 'NO_CANDIDATE'
    : confirmed.some((i) => i.state === 'OK') ? 'OK'
    : confirmed.length ? confirmed[0].state
    : drv.some((i) => i.state === 'BUS_UNCONFIRMED') ? 'BUS_UNCONFIRMED' : 'NOT_NVME';
  return {
    tctlC: m.cpu.tctlC, packagePowerW: m.cpu.packagePowerW, nvmeMaxC: temps.length ? Math.max.apply(null, temps) : null,
    states: { tctl: one('cpu.tctl'), packagePower: one('cpu.packagePower'), nvme: nvmeState },
    drives: m.drives.map((d) => ({ sensor: d.sensor, class: d.class, disk: d.disk, bus: d.bus, basis: d.basis, reason: d.reason }))
  };
}

if (require.main === module) {
  const a = process.argv.slice(2);
  const arg = (k) => { const i = a.indexOf(k); return i >= 0 ? a[i + 1] : null; };
  if (!arg('--read') || !arg('--sdb')) { console.error('usage: eval_frame.js --read <read.json> --sdb <sdb.json> [--drives <drives.json>]'); process.exit(2); }
  const out = evaluate(loadAbs(arg('--read')), loadAbs(arg('--sdb')), arg('--drives') ? loadAbs(arg('--drives')) : null);
  process.stdout.write(JSON.stringify(out, null, 1) + '\n');
}

module.exports = { evaluate };
