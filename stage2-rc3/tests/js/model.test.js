'use strict';
// node --test tests/js/  — 공유 모델의 규칙을 값으로 확인한다(합성 픽스처, 실측 아님).
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('path');
const fs = require('fs');
const ROOT = path.resolve(__dirname, '..', '..');
const M = require(path.join(ROOT, 'assets', 'iron-model.js'));
const R = require(path.join(ROOT, 'tools', 'run_model.js'));
const { rules, thresholds, gates } = R.cfg;
const fx = (n) => JSON.parse(fs.readFileSync(path.join(ROOT, 'tests', 'fixtures', n), 'utf8'));

test('Stage 1 기준을 그대로 쓴다 (72 °C, 7.0 A, 0.72, 3회)', () => {
  assert.equal(thresholds.gpuTemperatureC.default, 72);
  assert.equal(thresholds.wireViewPinCurrentA.default, 7.0);
  assert.equal(thresholds.pinApproachingShare, 0.72);
  assert.equal(thresholds.pinLatchReadings, 3);
  const m = R.frameResult('synthetic_full').model;
  assert.deepEqual(m.limits, { gpuTempC: 72, pinA: 7 });
});

test('완전한 데이터: 6핀 COMPLETE, 합계 COMPLETE, 핫스팟은 경고에 쓰지 않음, 단위 변환', () => {
  const { model: m, g2 } = R.frameResult('synthetic_full');
  assert.equal(m.wireview.completeness, 'COMPLETE');
  assert.equal(m.wireview.presentPins, 6);
  assert.equal(m.wireview.deltaA, 0.31);
  assert.equal(m.gpuPower.state, 'COMPLETE');
  assert.equal(m.gpuPower.totalW, 393.7);
  assert.equal(m.gpus[0].hotspotC, 78.9); // 72 이상이지만
  assert.equal(m.gpus[0].hot, false); // 코어 66.5 → 경고 아님
  assert.equal(m.gpuTemps.coreMaxC, 66.5);
  assert.equal(m.gpuTemps.hotspotMaxC, 78.9);
  assert.equal(m.gpus[1].vramUsedMB, 1536); // 1.5 GB
  assert.equal(m.ram.usedMB, 36864); // "36,864"
  assert.equal(m.wireview.ownership.state, 'UNCONFIRMED');
  assert.equal(g2.criteriaMet, true);
  assert.equal(g2.verdict, 'UNVERIFIED'); // 합성 데이터는 기준을 넘어도 PASS가 아니다
});

test('RC2 합성 픽스처: 핀 1개뿐이면 INCOMPLETE, 편차·OK 없음, GPU 합계 PARTIAL', () => {
  const { model: m } = R.frameResult('rc2_synthetic');
  assert.equal(m.wireview.completeness, 'INCOMPLETE');
  assert.equal(m.wireview.presentPins, 1);
  assert.equal(m.wireview.deltaA, null);
  assert.equal(m.gpuPower.state, 'PARTIAL');
  assert.equal(m.gpuPower.totalW, null);
  const s = M.summarize(m, { freshness: 'FRESH', pinAlert: false });
  assert.equal(s.wireViewStatus, 'INCOMPLETE (1/6)');
  assert.notEqual(s.wireViewStatus, 'OK');
  assert.equal(s.gpuPowerText, '일부 미확인');
});

test('SDB 단위가 다르면 이름이 같아도 채택하지 않는다', () => {
  const { model: m, g2 } = R.frameResult('synthetic_mismatch');
  assert.equal(m.gpus[1].powerW, null);
  assert.equal(m.mapping.unitMismatches.length, 1);
  assert.equal(m.mapping.unitMismatches[0].unit, '%');
  assert.equal(m.gpuPower.state, 'PARTIAL');
  assert.equal(m.mapping.mappingPct, 97.22);
  assert.equal(g2.criteriaMet, false);
  assert.deepEqual(g2.checks.filter((c) => !c.pass).map((c) => c.name), ['readToSdbMappingPct', 'blockingUnitMismatches', 'decimalCommaSuspects', 'gpu[1].power']);
  // 소수점 쉼표 "46,5"는 쉼표 제거 규칙으로 465가 된다 — 값은 그대로 두되 의심 목록으로 G2를 막는다
  assert.equal(m.dimms[0].temp, 465);
  assert.deepEqual(m.mapping.decimalCommaSuspects, ['DDR5 DIMM [#0] (SPD)|SPD Hub Temperature|1']);
});

test('래치는 서로 다른 HWiNFO 타임스탬프만 센다; WireView 해제는 GPU 경고에 영향 없음', () => {
  const f = R.seqResult('seq_latch_release').frames;
  assert.deepEqual(f.map((x) => x.pinAlert), [false, false, false, false, true, true, false, false, false, false, false]);
  assert.deepEqual(f.map((x) => x.pinOverCount), [1, 1, 2, 2, 3, 3, 0, 0, 1, 1, 0]);
  f.forEach((x) => assert.deepEqual(x.gpuHot, [true, false]));
  assert.equal(f[6].wireViewStatus, 'N/A');
  assert.equal(f[6].status, 'GPU 온도 주의');
  assert.equal(f[4].status, '핀 불균형 · GPU 온도 주의');
});

test('타임스탬프 정지 → STALE (6000 ms 초과)', () => {
  const f = R.seqResult('seq_frozen').frames;
  assert.equal(f[8].freshness, 'FRESH_BY_PROGRESS');
  assert.equal(f[8].frozenMs, 6000);
  assert.equal(f[9].freshness, 'STALE');
  assert.equal(f[9].wireViewStatus, 'STALE');
});

test('RS<=TS<=RE 위반·역행 → INVALID', () => {
  const r = R.seqResult('seq_invalid');
  assert.equal(r.invalidCount, 2);
  assert.deepEqual(r.frames.map((x) => x.freshness), ['FRESH_BY_PROGRESS', 'FRESH_BY_PROGRESS', 'INVALID', 'FRESH_BY_PROGRESS', 'INVALID', 'FRESH_BY_PROGRESS']);
});

test('ping 시계 보정 후 측정 나이로 STALE', () => {
  const f = R.seqResult('seq_age').frames;
  assert.deepEqual(f.map((x) => x.ageMs), [8050, 9050, 8050, 9050]);
  assert.ok(f.every((x) => x.freshness === 'STALE'));
});

test('응답이 끊기면 check()가 STALE을 낸다', () => {
  const tr = M.createTracker({ thresholds, gates });
  const m = R.frameResult('synthetic_full').model;
  tr.update(m, 1000);
  assert.equal(tr.check(7000).freshness, 'PENDING');
  assert.equal(tr.check(7001).freshness, 'STALE');
});

test('UI 기준 입력 검사는 Stage 1 NumericSetting과 같다', () => {
  const g = thresholds.gpuTemperatureC, p = thresholds.wireViewPinCurrentA;
  assert.equal(M.validateSetting('72', g).value, 72);
  assert.ok(M.validateSetting('72.5', g).error);
  assert.ok(M.validateSetting('96', g).error);
  assert.ok(M.validateSetting('54', g).error);
  assert.ok(M.validateSetting('', g).error);
  assert.ok(M.validateSetting('abc', g).error);
  assert.equal(M.validateSetting('6.5', p).value, 6.5);
  assert.ok(M.validateSetting('6.55', p).error);
  assert.ok(M.validateSetting('9.5', p).error);
  assert.throws(() => M.limitsOf({ thresholds, limits: { pinA: 9.5 } }));
  const read = M.parseRead(fx('seq_latch_release.json').frames[0].read);
  const sdb = M.parseSdb(fx('synthetic_full_sdb_v1.json'));
  const m = M.mapFrame(read, sdb, { source: 'SYNTHETIC', rules, thresholds, limits: { pinA: 8.0 } });
  assert.equal(m.wireview.anyPinOver, false); // 7.40 A < 8.0
  assert.equal(m.wireview.pins[2].level, 'APPROACHING'); // >= 8.0 x 0.72
});

test('값·형식·출처 검사', () => {
  assert.equal(M.parseValue('1,234.5'), 1234.5);
  assert.equal(M.parseValue('N/A'), null);
  assert.equal(M.parseValue('Yes'), null);
  assert.throws(() => M.parseRead({ Version: 2 }));
  assert.throws(() => M.parseSdb({}));
  const read = M.parseRead(fx('synthetic_full_read_v1.json'));
  assert.throws(() => M.mapFrame(read, {}, { source: 'LIVE?', rules, thresholds }));
  // SDB 메타 키는 정확히 세 개만 제외한다(이름이 t로 시작하는 리딩은 남긴다)
  const sdb = M.parseSdb({ Version: 1, S: { tReadingLocationX: { 1: { hide: 0, monitoring: 1, Unit: '°C', tReadingType: { eType: 1 } } }, tReadingType: { eType: 1 } } });
  assert.deepEqual(Object.keys(sdb), ['S|tReadingLocationX|1']);
});

// ---- 한국어 HWiNFO 실측(8.61-6135, 2026-12-05)에서 만든 비식별 픽스처: CPU Tctl · 패키지 전력 · 최대 기본 NVMe 온도 ----
function three(name) {
  const m = R.frameResult(name).model;
  const t = m.nvme.map((d) => d.temp).filter((x) => x !== null);
  return { tctl: m.cpu.tctlC, pkg: m.cpu.packagePowerW, nvme: t.length ? Math.max(...t) : null, m };
}
function item(m, label, sensor) { return m.mapping.items.find((i) => i.item === label && (sensor === undefined || i.sensor === sensor)); }

test('실측 한국어: Enhanced 그룹의 Tctl, 한국어 이름의 패키지 전력·디스크 온도를 SDB에 결합 (수정 전 셋 다 N/A)', () => {
  const r = three('real_ko');
  assert.deepEqual([r.tctl, r.pkg, r.nvme], [42.9, 30, 43]);
  assert.equal(item(r.m, 'cpu.packagePower').join, 'alias');
  assert.equal(item(r.m, 'cpu.tctl').join, 'exact');
  assert.deepEqual(r.m.cpu.groups, ['CPU [#0]: AMD Ryzen 7 9800X3D', 'CPU [#0]: AMD Ryzen 7 9800X3D: Enhanced']);
  assert.equal(r.m.cpu.name, 'AMD Ryzen 7 9800X3D');
});

test('영어 HWiNFO와 Enhanced 그룹이 먼저 오는 순서도 같은 값, CPU PPT는 패키지 전력으로 쓰지 않음', () => {
  for (const n of ['real_en', 'real_ko_enhanced_first']) {
    const r = three(n);
    assert.deepEqual([r.tctl, r.pkg, r.nvme], [42.9, 30, 43], n);
    assert.equal(r.m.cpu.name, 'AMD Ryzen 7 9800X3D', n);
  }
});

test('복수 CPU: CPU [#0]만 쓰고 다른 소켓 값을 섞거나 빌리지 않음', () => {
  assert.deepEqual([three('real_ko_two_cpus').tctl, three('real_ko_two_cpus').pkg], [42.9, 30]);
  const r = three('real_ko_cpu0_missing');
  assert.deepEqual([r.tctl, r.pkg], [null, null]);
  assert.match(item(r.m, 'cpu.tctl').reason, /다른 소켓 CPU \[#1\]의 값은 쓰지 않음/);
});

test('같은 이름의 리딩이 다른 값이면 모호해서 N/A, 같은 값이면 채택', () => {
  const r = three('real_ko_duplicate_tctl');
  assert.equal(r.tctl, null);
  assert.equal(item(r.m, 'cpu.tctl').state, 'AMBIGUOUS');
  assert.equal(three('real_ko_duplicate_same').tctl, 42.9);
});

test('단위 불일치는 채택하지 않음: 패키지 전력 N/A, 드라이브 A 제외 → 최대 기본 온도는 드라이브 B의 38', () => {
  const r = three('real_ko_unit_mismatch');
  assert.deepEqual([r.tctl, r.pkg, r.nvme], [42.9, null, 38]);
  assert.equal(item(r.m, 'cpu.packagePower').state, 'UNIT_MISMATCH');
});

test('NVMe: 보조 온도(디스크 온도 2/3)는 기본 온도로 쓰지 않음, 기본 온도 없는 드라이브는 N/A', () => {
  const r = three('real_ko_nvme_secondary_only');
  assert.equal(r.nvme, 43);
  assert.deepEqual(r.m.nvme.map((d) => d.temp), [43, null]);
  assert.equal(item(r.m, 'nvme.temp', 'S.M.A.R.T.: SSD B 1TB [G:]').state, 'NO_CANDIDATE');
});

test('별칭 표에 없는 현지화 이름은 추정하지 않고 N/A, 사유에 결합하지 못한 리딩을 남김', () => {
  const r = three('real_ko_unknown_alias');
  assert.equal(r.pkg, null);
  assert.match(item(r.m, 'cpu.packagePower').reason, /SDB와 결합하지 못한 리딩 1개/);
});

// ---- 센서 타입 검증(12-07 alias-cases.json 재현): 정확 이름(Tctl·드라이브 A)과 별칭(패키지 전력)에 같은 검사 ----
test('설정 검사: types가 있는 규칙(Tctl 1, 패키지 전력 5, NVMe 온도 1)의 단위는 type 이름과 맞음', () => {
  assert.deepEqual(M.checkRules(rules), []);
  assert.deepEqual([rules.groups.cpu.readings.tctl.types, rules.groups.cpu.readings.packagePower.types, rules.groups.nvme.readings.temp.types], [['1'], ['5'], ['1']]);
  const bad = JSON.parse(JSON.stringify(rules));
  bad.groups.cpu.readings.packagePower.units = ['V'];
  assert.match(M.checkRules(bad)[0], /type 5\(POWER\)에 단위 V/);
});

test('eType 누락은 type 키로 판정(호환, 사유 남김), 형식 오류·불일치·type 키 없음·예상 밖 type은 N/A', () => {
  const ok = three('type_etype_missing');
  assert.deepEqual([ok.tctl, ok.pkg, ok.nvme], [42.9, 30, 43]);
  assert.match(item(ok.m, 'cpu.packagePower').reason, /SDB eType 없음 — type 키 5\(POWER\)로 판정\(호환\)/);
  const cases = { type_etype_mismatch: 'TYPE_MISMATCH', type_etype_string: 'TYPE_INVALID', type_etype_float_null: 'TYPE_INVALID', type_no_type_key: 'TYPE_MISSING',
    type_unexpected_key: 'TYPE_MISMATCH', type_unexpected_key_etype: 'TYPE_MISMATCH' };
  for (const [n, state] of Object.entries(cases)) {
    const r = three(n);
    assert.deepEqual([r.tctl, r.pkg, r.nvme], [null, null, 38], n); // 드라이브 A 제외, B(정상)만
    assert.equal(item(r.m, 'cpu.tctl').state, state, n + ' Tctl(정확 이름)');
    assert.equal(item(r.m, 'cpu.packagePower').state, state, n + ' 패키지 전력(별칭)');
    assert.equal(item(r.m, 'nvme.temp', 'S.M.A.R.T.: SSD A 4TB [C:]').state, state, n + ' 드라이브 A');
  }
  // 문자열 eType은 누락이 아니라 형식 오류
  assert.match(item(three('type_etype_string').m, 'cpu.packagePower').reason, /eType 형식 오류: .*eType="5"/);
  // read·SDB type 키가 다르면 결합 자체가 안 됨
  const d = three('type_key_differs');
  assert.deepEqual([d.tctl, d.pkg], [null, null]);
});

// ---- 드라이브 버스: S.M.A.R.T. 그룹은 Windows 물리 디스크와 맞고 버스가 NVMe일 때만 ----
test('NVMe 43 + SATA 65 → 43, SATA만 → N/A (수정 전 65·65)', () => {
  const a = three('bus_nvme_sata');
  assert.equal(a.nvme, 43);
  assert.equal(item(a.m, 'nvme.temp', 'S.M.A.R.T.: SATA SSD C 1TB [E:]').state, 'NOT_NVME');
  const b = three('bus_sata_only');
  assert.equal(b.nvme, null);
  assert.match(item(b.m, 'nvme.temp').reason, /버스 SATA/);
});

test('장치 대응이 모호하거나 버스를 확인할 수 없으면 NVMe로 세지 않고 사유를 남김', () => {
  const unconfirmed = ['bus_no_inventory', 'bus_inventory_error', 'bus_same_model_no_letter', 'bus_letter_model_mismatch', 'bus_letters_span'];
  for (const n of unconfirmed) {
    const r = three(n);
    assert.equal(r.nvme, null, n);
    r.m.mapping.items.filter((i) => i.item === 'nvme.temp').forEach((i) => { assert.equal(i.state, 'BUS_UNCONFIRMED', n); assert.ok(i.reason, n); });
  }
  const u = three('bus_usb_raid_unknown');
  assert.equal(u.nvme, 43); // USB 55, RAID 70, Unknown 72, SCSI 74 제외
  assert.deepEqual(u.m.drives.map((d) => d.class), ['NVME', 'UNCONFIRMED', 'UNCONFIRMED', 'UNCONFIRMED', 'UNCONFIRMED']);
});

test('같은 모델 여러 대·드라이브 문자 없음·파티션 여러 개·일련번호·NVMe 세 대', () => {
  assert.equal(three('bus_same_model_letters').nvme, 43); // 같은 모델의 USB 외장 60은 드라이브 문자로 구분
  assert.equal(three('bus_same_model_serial').nvme, 43); // 괄호의 일련번호로 USB 디스크를 확인
  const nl = three('bus_no_letter');
  assert.equal(nl.nvme, 47); // 문자 없는 NVMe도 모델이 유일하면 확인
  assert.equal(nl.m.drives[1].basis, '모델명');
  assert.equal(three('bus_multi_partition').nvme, 43);
  const t = three('bus_three_nvme');
  assert.equal(t.nvme, 45); // 보조 온도 70은 넣지 않음
  assert.equal(t.m.nvme.length, 3);
});

test('모델명에 NVMe가 없어도 버스가 NVMe면 셈, 이름에 NVMe가 있어도 버스가 아니면 세지 않음', () => {
  const c = M.classifyDrive('S.M.A.R.T.: HX 1TB [G:]', { disks: [{ number: 1, model: 'HX 1TB', busType: 17, letters: ['G'] }] });
  assert.equal(c.class, 'NVME');
  const d = M.classifyDrive('S.M.A.R.T.: NVMe Brand 1TB [E:]', { disks: [{ number: 2, model: 'NVMe Brand 1TB', busType: 11, letters: ['E'] }] });
  assert.equal(d.class, 'NOT_NVME');
});

test('12-05 실측 원응답 140개 재생: NVMe 두 대 모두 확인, 최대 기본 온도 43 유지, Tctl·패키지 전력은 원값', () => {
  const rp = R.replayResult();
  const raw = fx('real_ko_replay_v1.json').frames;
  assert.equal(rp.frames.length, 140);
  rp.frames.forEach((f, i) => {
    assert.equal(f.nvmeMaxC, 43, 'frame ' + i);
    assert.equal(f.nvmeDrives, 2, 'frame ' + i);
    assert.equal(f.tctlC, Math.round(Number(raw[i].raw['0']) * 10) / 10);
    assert.equal(f.packagePowerW, Math.round(Number(raw[i].raw['1']) * 10) / 10);
  });
});
