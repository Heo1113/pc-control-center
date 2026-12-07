/*
 * IRON Stage 2 RC3 — HWiNFO REST read/sdb → IRON 모델 (순수 함수, 브라우저와 Node 공용, 외부 의존성 없음)
 *
 * 규칙의 출처
 *  - 형식: 공식 HWiNFO_REST_API_SKILL.md (malikm/HWiNFO@97f5d5d) — Version 1, type 키 0..8, Value는 문자열(천 단위 쉼표 제거),
 *          SDB 메타 객체는 정확히 tSensorLocation · tReadingLocation · tReadingType.
 *  - 경고 기준: config/iron_stage1_thresholds.json (IRON Stage 1 소스에서 추출).
 *  - 매핑: config/mapping_rules.json (이름은 후보만, 채택은 SDB 단위가 맞을 때만).
 *  - 신선도·게이트: config/gates.json.
 * 같은 규칙의 .NET 구현(poc/HWiNfoRestPoC)과 결과가 같아야 한다(tests/test_rc3_conformance.py).
 */
(function (root, factory) {
  if (typeof module === 'object' && module.exports) module.exports = factory();
  else root.IronModel = factory();
})(typeof self !== 'undefined' ? self : this, function () {
  'use strict';

  // LIVE: 브라우저가 지금 폴링 중인 값. LIVE_CAPTURE: 수집기가 HWiNFO64 소유 포트에서 기록한 실측 파일.
  // UNVERIFIED_ENDPOINT: 수집기가 기록했으나 응답한 프로세스가 HWiNFO64인지 확인하지 못한 파일. OFFLINE_JSON: 사용자가 연 JSON 파일.
  // SYNTHETIC: 합성 데이터. 게이트 PASS는 LIVE_CAPTURE만 가능하다.
  var SOURCES = ['LIVE', 'LIVE_CAPTURE', 'UNVERIFIED_ENDPOINT', 'OFFLINE_JSON', 'SYNTHETIC'];
  var SDB_META_KEYS = { tSensorLocation: true, tReadingLocation: true, tReadingType: true };
  var TYPE_NAMES = { '0': 'NONE', '1': 'TEMP', '2': 'VOLT', '3': 'FAN', '4': 'CURRENT', '5': 'POWER', '6': 'CLOCK', '7': 'USAGE', '8': 'OTHER' };

  // 쉼표 뒤가 1~2자리로 끝나면 천 단위 구분이 아니라 소수점 쉼표일 가능성(예: "64,8")
  var DECIMAL_COMMA = /,[0-9]{1,2}$/;

  function isObj(v) { return v !== null && typeof v === 'object' && !Array.isArray(v); }
  function round(v, d) { if (v === null || v === undefined || !isFinite(v)) return null; var f = Math.pow(10, d); return Math.round(v * f) / f; }

  function checkVersion(json, kind) {
    if (!isObj(json)) throw new Error(kind + ': JSON 객체가 아닙니다.');
    if (!Object.prototype.hasOwnProperty.call(json, 'Version')) throw new Error(kind + ": 'Version' 필드가 없습니다.");
    if (json.Version !== 1) throw new Error(kind + ': 지원하지 않는 Version ' + String(json.Version) + ' (지원: 1)');
  }

  /** Value 문자열 → 숫자. 공식 문서대로 쉼표(천 단위)를 제거한다. 숫자가 아니면 null(원문은 raw에 남김). */
  function parseValue(raw) {
    var s = String(raw).replace(/,/g, '').trim();
    if (!/^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$/.test(s)) return null;
    var n = Number(s);
    return isFinite(n) ? n : null;
  }

  /** GET /api/sensors/read → { ts: {rs, ts, re}, rows } */
  function parseRead(json) {
    checkVersion(json, 'read');
    var rows = [];
    function walk(sensor, node, path) {
      Object.keys(node).forEach(function (k) {
        var v = node[k];
        if (!isObj(v)) return;
        if (Object.prototype.hasOwnProperty.call(v, 'Value')) {
          var isType = /^\d+$/.test(k);
          var rPath = isType ? path : path.concat([k]);
          rows.push({
            sensor: sensor,
            path: rPath.join(' / '),
            name: rPath.length ? rPath[rPath.length - 1] : '',
            typeKey: isType ? k : '',
            raw: String(v.Value),
            num: parseValue(v.Value)
          });
        } else {
          walk(sensor, v, path.concat([k]));
        }
      });
    }
    Object.keys(json).forEach(function (sensor) { if (isObj(json[sensor])) walk(sensor, json[sensor], []); });
    var t = function (k) { return typeof json[k] === 'number' && isFinite(json[k]) ? json[k] : null; };
    return { ts: { rs: t('Timestamp RS ms'), ts: t('Timestamp ms'), re: t('Timestamp RE ms') }, timestampText: json.Timestamp ? String(json.Timestamp) : null, rows: rows };
  }

  /**
   * SDB 리딩의 tReadingType.eType: 명세의 0..8 정수면 { value }, 없으면(tReadingType이나 eType 키가 없음) { value: null, error: null },
   * 있는데 정수가 아니면(문자열·소수·null·불리언·객체, tReadingType이 객체가 아님) 형식 오류 { value: null, error: 원문 }.
   * 누락과 형식 오류를 구분한다(형식 오류는 채택하지 않음, 누락은 type 키로 판정 — mapping_rules.json typeCheck._note).
   */
  function eTypeOf(v) {
    if (!Object.prototype.hasOwnProperty.call(v, 'tReadingType')) return { value: null, error: null };
    var t = v.tReadingType;
    if (!isObj(t)) return { value: null, error: 'tReadingType=' + JSON.stringify(t) };
    if (!Object.prototype.hasOwnProperty.call(t, 'eType')) return { value: null, error: null };
    var e = t.eType;
    if (typeof e === 'number' && isFinite(e) && Math.floor(e) === e && e >= 0) return { value: e, error: null };
    return { value: null, error: JSON.stringify(e) };
  }

  /** GET /api/sensors/sdb → 키("센서|경로|타입") → { unit, eType, eTypeError, hide, monitoring } */
  function parseSdb(json) {
    checkVersion(json, 'sdb');
    var index = {};
    function walk(sensor, node, path) {
      Object.keys(node).forEach(function (k) {
        var v = node[k];
        if (!isObj(v) || SDB_META_KEYS[k]) return;
        if (Object.prototype.hasOwnProperty.call(v, 'hide')) {
          var isType = /^\d+$/.test(k);
          var rPath = isType ? path : path.concat([k]);
          var key = sensor + '|' + rPath.join(' / ') + '|' + (isType ? k : '');
          var et = eTypeOf(v);
          index[key] = {
            unit: typeof v.Unit === 'string' ? v.Unit : '',
            eType: et.value,
            eTypeError: et.error,
            hide: v.hide === 1 || v.hide === true,
            monitoring: !(v.monitoring === 0 || v.monitoring === false)
          };
        } else {
          walk(sensor, v, path.concat([k]));
        }
      });
    }
    Object.keys(json).forEach(function (sensor) { if (isObj(json[sensor])) walk(sensor, json[sensor], []); });
    return index;
  }

  function keyOf(row) { return row.sensor + '|' + row.path + '|' + row.typeKey; }

  function normUnit(unit, rules) {
    var u = String(unit || '').trim();
    var canon = Object.keys(rules.units);
    for (var i = 0; i < canon.length; i++) {
      if (rules.units[canon[i]].indexOf(u) >= 0) return canon[i];
    }
    return u === '' ? '' : '?' + u;
  }

  /** 값을 기본 단위로: MB 기준(GB → ×1024), °C 기준(°F → 변환). */
  function toBase(num, unit) {
    if (num === null) return null;
    if (unit === 'GB') return num * 1024;
    if (unit === '°F') return (num - 32) * 5 / 9;
    return num;
  }

  /**
   * 한 프레임(read 1회)을 IRON 모델로. 상태가 없는 함수다(래치·신선도는 createTracker).
   * opts: { source, rules, thresholds }
   */
  /** Stage 1 NumericSetting과 같은 검사: 숫자, 범위, 소수 자릿수. 통과하면 { value }, 아니면 { error }. */
  function validateSetting(text, spec) {
    var t = String(text === null || text === undefined ? '' : text).trim();
    var range = spec.min.toFixed(spec.decimals) + '~' + spec.max.toFixed(spec.decimals);
    if (t === '') return { error: '값을 입력하세요 (' + range + ').' };
    if (!/^[+-]?(\d+(\.\d*)?|\.\d+)$/.test(t)) return { error: '숫자로 입력하세요 (' + range + ').' };
    var dot = t.indexOf('.');
    if (dot >= 0 && t.length - dot - 1 > spec.decimals) return { error: spec.decimals === 0 ? '정수로 입력하세요 (' + range + ').' : '소수 ' + spec.decimals + '자리까지 입력하세요 (' + range + ').' };
    var v = Number(t);
    if (v < spec.min || v > spec.max) return { error: range + ' 범위로 입력하세요.' };
    return { value: v };
  }

  /** 적용할 UI 주의 기준. opts.limits 가 없으면 Stage 1 기본값. 범위를 벗어난 값은 거부(예외). */
  function limitsOf(opts) {
    var th = opts.thresholds, l = opts.limits || {};
    var g = l.gpuTempC === undefined || l.gpuTempC === null ? th.gpuTemperatureC['default'] : l.gpuTempC;
    var p = l.pinA === undefined || l.pinA === null ? th.wireViewPinCurrentA['default'] : l.pinA;
    if (validateSetting(String(g), th.gpuTemperatureC).error) throw new Error('GPU 온도 기준이 Stage 1 범위 밖: ' + g);
    if (validateSetting(String(p), th.wireViewPinCurrentA).error) throw new Error('핀 전류 기준이 Stage 1 범위 밖: ' + p);
    return { gpuTempC: g, pinA: p };
  }

  /**
   * 현지화 이름 → SDB 이름(영어). HWiNFO REST에는 언어와 무관한 식별자가 없어(read는 이름·type 키·Value만) 실측으로 확인한
   * 별칭(mapping_rules.json readingAliases)만 씁니다. 표에 없는 이름은 그대로 둡니다(추정하지 않음).
   */
  function aliasIndex(rules) {
    var idx = {};
    var a = rules.readingAliases || {};
    Object.keys(a).forEach(function (canon) {
      if (canon.charAt(0) === '_') return;
      a[canon].forEach(function (n) { idx[n] = canon; });
    });
    return idx;
  }

  function typeName(k) { return k === '' ? '(없음)' : k + '(' + (TYPE_NAMES[k] || '?') + ')'; }

  /**
   * 규칙에 types(허용 type 키)가 있으면 정확 결합·별칭 결합 모두 같은 검사: read type 키가 있어야 하고(명세: type은 항상 트리 단계),
   * 허용 목록에 있어야 하며, SDB eType이 형식에 맞는 정수이고 type 키와 같아야 한다(eType이 없으면 type 키로 판정, 호환).
   * 실패하면 사유 문자열(TYPE_MISSING / TYPE_INVALID / TYPE_MISMATCH 접두), 통과하면 null.
   */
  function typeProblem(r, rule) {
    if (!rule.types) return null;
    var unit = r.unit ? ' (' + r.unit + ')' : '';
    if (r.typeKey === '') return 'type 키 없음: ' + r.key + unit;
    if (rule.types.indexOf(r.typeKey) < 0) return 'type 불일치: ' + r.key + ' type ' + typeName(r.typeKey) + unit + ' — 허용 ' + rule.types.map(typeName).join('/');
    if (r.eTypeError !== null && r.eTypeError !== undefined) return 'eType 형식 오류: ' + r.key + ' eType=' + r.eTypeError;
    if (r.eType !== null && String(r.eType) !== r.typeKey) return 'type 불일치: ' + r.key + ' SDB eType ' + typeName(String(r.eType)) + ' ≠ type 키 ' + typeName(r.typeKey);
    return null;
  }

  var WHY_STATES = [['단위 불일치', 'UNIT_MISMATCH'], ['type 불일치', 'TYPE_MISMATCH'], ['eType 형식 오류', 'TYPE_INVALID'], ['type 키 없음', 'TYPE_MISSING'], ['SDB에 없음', 'NOT_IN_SDB']];
  function stateOf(why) {
    for (var i = 0; i < WHY_STATES.length; i++) {
      var p = WHY_STATES[i][0];
      if (why.some(function (w) { return w.indexOf(p) === 0; })) return WHY_STATES[i][1];
    }
    return 'NO_VALUE';
  }

  /**
   * 설정 자체 검사: types가 있는 규칙은 typeCheck.typeUnits(명세의 type 이름에 맞는 단위)와 규칙 단위가 어긋나지 않아야 한다
   * (예: type 5 POWER에 단위 V를 허용하면 안 됨). 문제 목록(빈 배열이면 통과).
   */
  function checkRules(rules) {
    var out = [], tu = (rules.typeCheck || {}).typeUnits || {};
    Object.keys(rules.groups).forEach(function (g) {
      var rd = rules.groups[g].readings || {};
      Object.keys(rd).forEach(function (k) {
        var r = rd[k];
        if (!r.types) return;
        r.types.forEach(function (t) {
          if (!TYPE_NAMES[t]) out.push(g + '.' + k + ': 명세에 없는 type ' + t);
          else if (!tu[t]) out.push(g + '.' + k + ': type ' + t + '의 단위 표 없음');
          else r.units.forEach(function (u) { if (tu[t].indexOf(u) < 0) out.push(g + '.' + k + ': type ' + typeName(t) + '에 단위 ' + u); });
        });
      });
    });
    return out;
  }

  // Windows STORAGE_BUS_TYPE (= MSFT_Disk.BusType). NVMe(17)만 NVMe로 센다.
  var BUS_NAMES = { 0: 'Unknown', 1: 'SCSI', 2: 'ATAPI', 3: 'ATA', 4: '1394', 5: 'SSA', 6: 'Fibre Channel', 7: 'USB', 8: 'RAID', 9: 'iSCSI', 10: 'SAS', 11: 'SATA',
    12: 'SD', 13: 'MMC', 14: 'Virtual', 15: 'File Backed Virtual', 16: 'Storage Spaces', 17: 'NVMe', 18: 'SCM', 19: 'UFS' };
  // NVMe가 아닌 것이 확실한 버스. 그 밖(Unknown·SCSI·USB·RAID·Storage Spaces·모르는 값)은 뒤의 실제 프로토콜을 확인할 수 없어 '미확인'.
  var NOT_NVME_BUS = { 2: true, 3: true, 4: true, 5: true, 6: true, 9: true, 10: true, 11: true, 12: true, 13: true, 14: true, 15: true, 18: true, 19: true };
  function busName(t) { return BUS_NAMES[t] !== undefined ? BUS_NAMES[t] : 'BusType ' + t; }
  function normModel(s) {
    return String(s || '').toLowerCase().replace(/\s+/g, ' ').trim().replace(/ (ata|scsi|usb) (disk )?device$/, '');
  }

  /** "S.M.A.R.T.: <모델> (<괄호>) [C:, D:]" → { model, base, paren, letters } (괄호·문자는 없을 수 있음). */
  function driveName(sensor) {
    var rest = sensor.replace(/^S\.M\.A\.R\.T\.:\s*/, '');
    var letters = [];
    var m = /\[([^\]]*)\]\s*$/.exec(rest);
    if (m) {
      var toks = m[1].split(/[\s,;]+/).filter(function (x) { return x !== ''; });
      if (toks.length && toks.every(function (x) { return /^[A-Za-z]:$/.test(x); })) {
        letters = toks.map(function (x) { return x.charAt(0).toUpperCase(); });
        rest = rest.slice(0, m.index);
      }
    }
    rest = rest.trim();
    var p = /\(([^()]+)\)$/.exec(rest);
    return { model: rest, base: p ? rest.slice(0, p.index).trim() : rest, paren: p ? p[1].trim() : null, letters: letters };
  }

  /**
   * HWiNFO 드라이브 그룹을 Windows 물리 디스크 목록(opts.drives: { disks: [{ number, model, friendlyName, serial, busType, letters }], error })과
   * 맞춘다. 근거는 그룹 이름의 일련번호(괄호, 정확히 같을 때) → 드라이브 문자(모든 문자를 가진 디스크가 하나 + 모델명 일치) → 모델명
   * (같은 모델 디스크가 하나)의 순서. 그룹 이름의 "NVMe" 같은 글자로는 판단하지 않는다. 맞는 디스크의 버스가 NVMe(17)일 때만 NVME,
   * 확실히 다른 버스면 NOT_NVME, 대응이 모호하거나 버스를 확인할 수 없으면 UNCONFIRMED(사유와 함께, NVMe로 세지 않음).
   */
  function classifyDrive(sensor, inv) {
    var n = driveName(sensor);
    var out = { sensor: sensor, class: 'UNCONFIRMED', disk: null, busType: null, bus: null, basis: null, letters: n.letters, reason: null };
    if (!inv) { out.reason = 'Windows 장치 목록 없음 — 버스를 확인할 수 없어 NVMe로 세지 않음'; return out; }
    if (inv.error) { out.reason = 'Windows 장치 목록을 읽지 못함(' + inv.error + ') — NVMe로 세지 않음'; return out; }
    var disks = (inv.disks || []).filter(isObj);
    function names(d) { return [d.model, d.friendlyName].filter(function (x) { return typeof x === 'string' && x.trim() !== ''; }).map(normModel); }
    function sameModel(d, text) { return text !== '' && names(d).indexOf(normModel(text)) >= 0; }
    function modelOk(d) { return sameModel(d, n.model) || (n.paren !== null && sameModel(d, n.base)); }
    // Windows 장치 이름이 잘린 경우(SCSI 변환 제품명 16자 등): 드라이브 문자로 디스크가 하나로 정해졌을 때만, 12자 이상의 앞부분 일치를 인정
    function prefixOk(d) {
      var xs = [normModel(n.model)].concat(n.paren !== null ? [normModel(n.base)] : []);
      return names(d).some(function (y) { return y.length >= 12 && xs.some(function (x) { return x.length > y.length && x.indexOf(y) === 0; }); });
    }
    function nums(list) { return list.map(function (d) { return d.number; }).join(', '); }
    function shown(d) { return d.friendlyName || d.model || '?'; }
    var hit = null, basis = null;
    if (n.paren !== null) {
      var bySerial = disks.filter(function (d) { return typeof d.serial === 'string' && d.serial.trim() !== '' && d.serial.trim().toLowerCase() === n.paren.toLowerCase(); });
      if (bySerial.length === 1) { hit = bySerial[0]; basis = '일련번호'; }
    }
    if (hit === null && n.letters.length) {
      var L = n.letters.map(function (x) { return x + ':'; }).join(', ');
      var byLetters = disks.filter(function (d) {
        var dl = (d.letters || []).map(function (x) { return String(x).toUpperCase(); });
        return n.letters.every(function (x) { return dl.indexOf(x) >= 0; });
      });
      if (byLetters.length === 0) { out.reason = '드라이브 문자 ' + L + '을(를) 모두 가진 Windows 디스크 없음 — NVMe로 세지 않음'; return out; }
      if (byLetters.length > 1) { out.reason = '드라이브 문자 ' + L + '이(가) 디스크 여러 개(' + nums(byLetters) + ')에 걸침 — 어느 디스크인지 모호, NVMe로 세지 않음'; return out; }
      if (modelOk(byLetters[0])) { hit = byLetters[0]; basis = '드라이브 문자 ' + L + '·모델명'; }
      else if (prefixOk(byLetters[0])) { hit = byLetters[0]; basis = '드라이브 문자 ' + L + '·모델명 앞부분(Windows 이름 잘림)'; }
      else {
        out.reason = '드라이브 문자 ' + L + '은(는) 디스크 ' + byLetters[0].number + '와 맞지만 모델명이 다름(HWiNFO "' + n.model + '", Windows "' + shown(byLetters[0]) + '") — NVMe로 세지 않음';
        return out;
      }
    }
    if (hit === null) {
      var byModel = disks.filter(modelOk);
      if (byModel.length === 0) { out.reason = '모델명 "' + n.model + '"인 Windows 디스크 없음' + (n.letters.length ? '' : '(드라이브 문자도 없음)') + ' — NVMe로 세지 않음'; return out; }
      if (byModel.length > 1) { out.reason = '같은 모델 디스크 ' + byModel.length + '개(' + nums(byModel) + ') — 드라이브 문자·일련번호로 구분할 수 없어 모호, NVMe로 세지 않음'; return out; }
      hit = byModel[0]; basis = '모델명';
    }
    out.disk = typeof hit.number === 'number' ? hit.number : null;
    out.busType = typeof hit.busType === 'number' ? hit.busType : null;
    out.bus = out.busType === null ? null : busName(out.busType);
    out.basis = basis;
    var who = 'Windows 디스크 ' + out.disk + '(' + basis + ')';
    if (out.busType === 17) { out.class = 'NVME'; out.reason = who + ' 버스 NVMe'; }
    else if (out.busType !== null && NOT_NVME_BUS[out.busType]) { out.class = 'NOT_NVME'; out.reason = who + ' 버스 ' + out.bus + ' — NVMe 최대 기본 온도에 넣지 않음'; }
    else {
      out.reason = who + ' 버스 ' + (out.bus || '없음') + ' — ' + (out.busType === 8 ? 'RAID 컨트롤러 뒤의 실제 프로토콜' : out.busType === 7 ? 'USB 연결 장치 내부의 프로토콜' : '실제 프로토콜') + '을 확인할 수 없어 NVMe로 세지 않음';
    }
    return out;
  }

  function mapFrame(read, sdbIndex, opts) {
    if (SOURCES.indexOf(opts.source) < 0) throw new Error('알 수 없는 데이터 출처: ' + opts.source);
    var rules = opts.rules, th = opts.thresholds, lim = limitsOf(opts);
    var mapped = 0, unmapped = [], mismatches = [], candidates = {}, resolved = {}, commaSuspects = [], items = [], aliasJoins = 0;
    var aliases = aliasIndex(rules);
    var rows = read.rows.map(function (r) {
      var key = keyOf(r);
      var meta = sdbIndex[key];
      var name = r.name, sdbKey = key, join = meta ? 'exact' : null;
      if (!meta && Object.prototype.hasOwnProperty.call(aliases, r.name)) {
        // 같은 센서 그룹·같은 type 키의 SDB 리딩에만 결합한다. type 키·eType·단위 검사는 정확 결합과 같이 pick에서 한다.
        var parts = r.path.split(' / ');
        parts[parts.length - 1] = aliases[r.name];
        var alt = r.sensor + '|' + parts.join(' / ') + '|' + r.typeKey;
        var m = sdbIndex[alt];
        if (m) { meta = m; name = aliases[r.name]; sdbKey = alt; join = 'alias'; aliasJoins++; }
      }
      if (meta) mapped++; else unmapped.push(key);
      if (DECIMAL_COMMA.test(r.raw.trim())) commaSuspects.push(key);
      return { sensor: r.sensor, path: r.path, name: name, typeKey: r.typeKey, raw: r.raw, num: r.num, unit: meta ? normUnit(meta.unit, rules) : null, key: key, sdbKey: sdbKey, join: join,
        eType: meta ? meta.eType : null, eTypeError: meta ? meta.eTypeError || null : null };
    });

    /**
     * 규칙에 맞는 첫 리딩. 이름이 맞아도 단위가 다르면 거부 사유를 남긴다. 같은 이름의 리딩이 여럿이고 값이 다르면 모호해서
     * 채택하지 않는다(N/A). 항목마다 결과와 사유를 mapping.items에 남긴다(REST 연결 성공과 센서 매핑 성공을 따로 진단).
     */
    function pick(list, rule, label, sensor) {
      var re = new RegExp(rule.name);
      var found = null, ambiguous = null, why = [];
      list.forEach(function (r) {
        if (!re.test(r.name)) return;
        (candidates[label] = candidates[label] || []).push(r.key);
        if (r.unit === null) { why.push('SDB에 없음: ' + r.key); return; } // unmapped로 따로 집계
        var tp = typeProblem(r, rule);
        if (tp) { why.push(tp); return; }
        if (rule.units.indexOf(r.unit) < 0) {
          mismatches.push({ item: label, key: r.key, unit: r.unit, allowed: rule.units });
          why.push('단위 불일치: ' + r.key + ' (' + r.unit + ')' + (rule.types ? ' — type ' + typeName(r.typeKey) + ' 허용 단위 ' + rule.units.join('/') : ''));
          return;
        }
        if (r.num === null) { why.push('숫자 아님: ' + r.key); return; }
        if (found === null) { found = r; return; }
        if (r.name === found.name && round(r.num, 6) !== round(found.num, 6)) ambiguous = r;
      });
      var item = { item: label, sensor: sensor === undefined ? null : sensor, state: 'OK', key: null, join: null, reason: null };
      if (found !== null && ambiguous !== null) {
        item.state = 'AMBIGUOUS';
        item.reason = '같은 이름의 리딩이 다른 값: ' + found.key + ' = ' + found.raw + ', ' + ambiguous.key + ' = ' + ambiguous.raw;
        found = null;
      } else if (found !== null) {
        item.key = found.key; item.join = found.join;
        var notes = [];
        if (found.join === 'alias') notes.push('현지화 이름을 SDB 리딩 ' + found.sdbKey + '에 결합');
        if (rule.types && found.eType === null) notes.push('SDB eType 없음 — type 키 ' + typeName(found.typeKey) + '로 판정(호환)');
        if (notes.length) item.reason = notes.join('; ');
      } else {
        item.state = why.length ? stateOf(why) : 'NO_CANDIDATE';
        var loose = list.filter(function (r) { return r.unit === null; }).map(function (r) { return r.key; });
        item.reason = why.length ? why.join('; ') : '이름이 맞는 리딩 없음' + (loose.length ? ' — SDB와 결합하지 못한 리딩 ' + loose.length + '개: ' + loose.slice(0, 3).join(', ') : '');
      }
      items.push(item);
      resolved[label] = found ? found.key : null;
      return found;
    }
    function val(r, decimals) { return r ? round(toBase(r.num, r.unit), decimals) : null; }
    function groupBy(sensorRe) {
      var re = new RegExp(sensorRe);
      var map = {};
      rows.forEach(function (r) { var m = re.exec(r.sensor); if (m) (map[r.sensor] = map[r.sensor] || { m: m, rows: [] }).rows.push(r); });
      return map;
    }

    // CPU: 같은 물리 CPU([#n] 번호가 같은 그룹: 기본 그룹과 ": Enhanced" 그룹 등)를 합치고, 가장 작은 번호만 쓴다(다른 소켓과 섞지 않음).
    var g = rules.groups;
    var cpuGroups = groupBy(g.cpu.sensor);
    var cpuSockets = {};
    Object.keys(cpuGroups).forEach(function (s) {
      var idx = Number(cpuGroups[s].m[1]);
      var e = cpuSockets[idx] = cpuSockets[idx] || { names: [], rows: [] };
      e.names.push(s);
      e.rows = e.rows.concat(cpuGroups[s].rows);
    });
    var socketIdx = Object.keys(cpuSockets).map(Number).sort(function (a, b) { return a - b; });
    var cpuSocket = socketIdx.length ? cpuSockets[socketIdx[0]] : { names: [], rows: [] };
    var cpuShort = cpuSocket.names.map(function (n) { return n.replace(/^CPU \[#\d+\]:\s*/, '').trim(); });
    // 이름: 그 CPU의 다른 그룹 이름 모두의 앞부분인 이름(기본 그룹), 없으면 첫 그룹
    var cpuName = cpuShort.filter(function (n) { return cpuShort.every(function (o) { return o.indexOf(n) === 0; }); })[0] || cpuShort[0] || null;
    var cpuLabel = socketIdx.length ? 'CPU [#' + socketIdx[0] + ']' : null;
    var cpu = {
      name: cpuName,
      index: socketIdx.length ? socketIdx[0] : null,
      groups: cpuSocket.names.slice(),
      tctlC: val(pick(cpuSocket.rows, g.cpu.readings.tctl, 'cpu.tctl', cpuLabel), 1),
      packagePowerW: val(pick(cpuSocket.rows, g.cpu.readings.packagePower, 'cpu.packagePower', cpuLabel), 1),
      usagePct: val(pick(cpuSocket.rows, g.cpu.readings.usage, 'cpu.usage', cpuLabel), 1),
      otherSockets: socketIdx.slice(1)
    };
    if (cpu.otherSockets.length) {
      items.forEach(function (it) {
        if (it.sensor === cpuLabel && it.state !== 'OK') it.reason += ' (다른 소켓 ' + cpu.otherSockets.map(function (i) { return 'CPU [#' + i + ']'; }).join(', ') + '의 값은 쓰지 않음)';
      });
    }

    // GPUs: HWiNFO가 한 GPU를 여러 센서 그룹으로 낼 수 있으므로 [#n] 번호로 묶는다.
    var gpuGroups = groupBy(g.gpu.sensor);
    var byIndex = {};
    Object.keys(gpuGroups).forEach(function (s) {
      var idx = Number(gpuGroups[s].m[1]);
      var e = byIndex[idx] = byIndex[idx] || { index: idx, names: [], rows: [] };
      e.names.push(s);
      e.rows = e.rows.concat(gpuGroups[s].rows);
    });
    // SDB에만 있는 GPU도 "있어야 하는 GPU"로 센다(합계 PARTIAL 판정).
    var sdbGpuIdx = {};
    var gre = new RegExp(g.gpu.sensor);
    Object.keys(sdbIndex).forEach(function (k) { var m = gre.exec(k.split('|')[0]); if (m) sdbGpuIdx[Number(m[1])] = true; });
    Object.keys(byIndex).forEach(function (k) { sdbGpuIdx[Number(k)] = true; });
    var gpuIdx = Object.keys(sdbGpuIdx).map(Number).sort(function (a, b) { return a - b; });
    var gpus = gpuIdx.map(function (i) {
      var e = byIndex[i] || { index: i, names: [], rows: [] };
      var R = g.gpu.readings, L = 'gpu[' + i + '].';
      var core = val(pick(e.rows, R.coreTemp, L + 'coreTemp'), 1);
      return {
        index: i,
        name: e.names.length ? e.names[0].replace(/^GPU \[#\d+\]:\s*/, '').trim() : null,
        coreTempC: core,
        hotspotC: val(pick(e.rows, R.hotspotTemp, L + 'hotspotTemp'), 1),
        memJunctionC: val(pick(e.rows, R.memJunctionTemp, L + 'memJunctionTemp'), 1),
        powerW: val(pick(e.rows, R.power, L + 'power'), 1),
        loadPct: val(pick(e.rows, R.load, L + 'load'), 1),
        vramUsedMB: val(pick(e.rows, R.vramUsed, L + 'vramUsed'), 0),
        clockMHz: val(pick(e.rows, R.clock, L + 'clock'), 0),
        // Stage 1 규칙: 코어 온도만 비교. 핫스팟으로 대신하지 않는다.
        hot: core === null ? null : core >= lim.gpuTempC
      };
    });
    var powers = gpus.map(function (x) { return x.powerW; });
    var reported = powers.filter(function (p) { return p !== null && p >= 0; }).length;
    var gpuPower = {
      state: gpus.length === 0 || reported === 0 ? 'UNAVAILABLE' : reported === gpus.length ? 'COMPLETE' : 'PARTIAL',
      totalW: null, reported: reported, expected: gpus.length
    };
    if (gpuPower.state === 'COMPLETE') gpuPower.totalW = round(powers.reduce(function (a, b) { return a + b; }, 0), 1);
    function maxOf(key) { var v = gpus.map(function (x) { return x[key]; }).filter(function (x) { return x !== null; }); return v.length ? Math.max.apply(null, v) : null; }
    var gpuTemps = { coreMaxC: maxOf('coreTempC'), hotspotMaxC: maxOf('hotspotC'), memJunctionMaxC: maxOf('memJunctionC') };

    // RAM
    var ramGroups = groupBy(g.ram.sensor);
    var ramRows = [];
    Object.keys(ramGroups).forEach(function (s) { ramRows = ramRows.concat(ramGroups[s].rows); });
    var ram = {
      usedMB: val(pick(ramRows, g.ram.readings.usedMB, 'ram.usedMB'), 0),
      availableMB: val(pick(ramRows, g.ram.readings.availableMB, 'ram.availableMB'), 0),
      loadPct: val(pick(ramRows, g.ram.readings.loadPct, 'ram.loadPct'), 1)
    };

    // DIMM / NVMe (여러 개)
    function many(groupRule, readingRules, labelPrefix) {
      var groups = groupBy(groupRule.sensor);
      return Object.keys(groups).map(function (s) {
        var out = { sensor: s };
        Object.keys(readingRules).forEach(function (k) { out[k] = val(pick(groups[s].rows, readingRules[k], labelPrefix + '.' + k, s), 1); });
        return out;
      });
    }
    var dimms = many(g.dimm, g.dimm.readings, 'dimm');
    // NVMe: S.M.A.R.T. 그룹이라는 이유만으로 세지 않는다. Windows 물리 디스크와 맞고 버스가 NVMe인 그룹만(classifyDrive).
    var driveGroups = groupBy(g.nvme.sensor);
    var drives = [], nvme = [];
    Object.keys(driveGroups).forEach(function (s) {
      var c = classifyDrive(s, opts.drives);
      drives.push(c);
      if (c.class !== 'NVME') {
        items.push({ item: 'nvme.temp', sensor: s, state: c.class === 'NOT_NVME' ? 'NOT_NVME' : 'BUS_UNCONFIRMED', key: null, join: null, reason: c.reason });
        return;
      }
      var o = { sensor: s, disk: c.disk };
      Object.keys(g.nvme.readings).forEach(function (k) {
        o[k] = val(pick(driveGroups[s].rows, g.nvme.readings[k], 'nvme.' + k, s), 1);
        var it = items[items.length - 1];
        if (k === 'temp') it.reason = (it.reason ? it.reason + '; ' : '') + c.reason;
      });
      nvme.push(o);
    });

    // WireView: 핀 번호와 단위로 전류·전압·전력을 가른다.
    var wvRule = g.wireview;
    var wvRe = new RegExp(wvRule.sensor);
    var wvRows = rows.filter(function (r) { return wvRe.test(r.sensor); });
    var wireview = { present: wvRows.length > 0, completeness: 'ABSENT', presentPins: 0, pins: [], totalW: null, temperaturesC: [], deltaA: null, ownership: { state: 'UNCONFIRMED', basis: 'REST 센서 노출만으로는 USB 소유권을 확정하지 않음 — 운영자 확인·프로세스·PnP 증거 필요' } };
    if (wireview.present) {
      var pinRe = new RegExp(wvRule.pinName);
      var pins = [1, 2, 3, 4, 5, 6].map(function (n) { return { pin: n, currentA: null, voltageV: null, powerW: null, level: 'N/A' }; });
      wvRows.forEach(function (r) {
        var m = pinRe.exec(r.path);
        if (!m) return;
        var p = pins[Number(m[1]) - 1];
        if (r.unit === null || r.num === null) return;
        if (wvRule.pinUnits.currentA.indexOf(r.unit) >= 0 && p.currentA === null) { p.currentA = round(r.num, 2); resolved['wireview.pin' + m[1]] = r.key; }
        else if (wvRule.pinUnits.voltageV.indexOf(r.unit) >= 0 && p.voltageV === null) p.voltageV = round(r.num, 2);
        else if (wvRule.pinUnits.powerW.indexOf(r.unit) >= 0 && p.powerW === null) p.powerW = round(r.num, 1);
        else if (wvRule.pinUnits.currentA.indexOf(r.unit) < 0 && wvRule.pinUnits.voltageV.indexOf(r.unit) < 0 && wvRule.pinUnits.powerW.indexOf(r.unit) < 0) {
          mismatches.push({ item: 'wireview.pin' + m[1], key: r.key, unit: r.unit, allowed: ['A', 'V', 'W'] });
        }
      });
      var limit = lim.pinA;
      pins.forEach(function (p) {
        if (p.currentA === null) return;
        p.level = p.currentA >= limit ? 'OVER' : p.currentA >= limit * th.pinApproachingShare ? 'APPROACHING' : 'NORMAL';
      });
      var amps = pins.map(function (p) { return p.currentA; }).filter(function (a) { return a !== null; });
      pins.forEach(function (p) { if (p.currentA === null) resolved['wireview.pin' + p.pin] = null; });
      wireview.pins = pins;
      wireview.presentPins = amps.length;
      wireview.completeness = amps.length === 6 ? 'COMPLETE' : 'INCOMPLETE';
      // 6핀이 모두 있을 때만 편차(최대-최소)를 낸다. 일부만으로 낸 편차는 실제보다 작을 수 있다.
      wireview.deltaA = amps.length === 6 ? round(Math.max.apply(null, amps) - Math.min.apply(null, amps), 2) : null;
      var tot = pick(wvRows.filter(function (r) { return !pinRe.test(r.path); }), wvRule.totalPower, 'wireview.totalPower');
      wireview.totalW = tot ? round(tot.num, 1) : null;
      var tRe = new RegExp(wvRule.temperature.name);
      wireview.temperaturesC = wvRows.filter(function (r) { return tRe.test(r.name) && wvRule.temperature.units.indexOf(r.unit) >= 0 && r.num !== null; })
        .map(function (r) { return { name: r.path, valueC: round(toBase(r.num, r.unit), 1) }; });
      wireview.anyPinOver = pins.some(function (p) { return p.level === 'OVER'; });
    }

    return {
      source: opts.source,
      limits: lim,
      hwinfo: {
        timestampMs: read.ts.ts, timestampRsMs: read.ts.rs, timestampReMs: read.ts.re,
        readoutMs: read.ts.ts !== null && read.ts.rs !== null ? round(read.ts.ts - read.ts.rs, 1) : null,
        jsonBuildMs: read.ts.re !== null && read.ts.ts !== null ? round(read.ts.re - read.ts.ts, 1) : null,
        ordered: read.ts.rs !== null && read.ts.ts !== null && read.ts.re !== null && read.ts.rs > 0 && read.ts.rs <= read.ts.ts && read.ts.ts <= read.ts.re
      },
      cpu: cpu, gpus: gpus, gpuPower: gpuPower, gpuTemps: gpuTemps, ram: ram, dimms: dimms, nvme: nvme, drives: drives, wireview: wireview,
      mapping: {
        readings: rows.length, mappedToSdb: mapped,
        mappingPct: rows.length ? round(mapped * 100 / rows.length, 2) : 0,
        aliasJoins: aliasJoins,
        unmappedKeys: unmapped.slice(0, 50), unitMismatches: mismatches, candidates: candidates, resolved: resolved, items: items,
        decimalCommaSuspects: commaSuspects.slice(0, 50), decimalCommaSuspectCount: commaSuspects.length
      }
    };
  }

  /**
   * 프레임 사이의 상태: HWiNFO 타임스탬프 기반 신선도와 Stage 1 핀 래치.
   * 래치는 '서로 다른 HWiNFO 타임스탬프'만 센다(1초 폴링·2초 갱신이면 같은 측정이 두 번 오므로).
   */
  function createTracker(opts) {
    var th = opts.thresholds, fresh = opts.gates.freshness;
    var st = { lastTs: null, lastAdvanceAt: null, pinOverCount: 0, pinLatched: false, offsetMs: null, invalid: 0 };
    return {
      /** /api/ping 의 t 와 요청 전후 시각(t0,t3)으로 서버-클라이언트 시계 차이를 잡는다(공식 문서의 방식). */
      setClockOffset: function (pingT, t0, t3) { st.offsetMs = pingT - (t0 + t3) / 2; },
      /** 새 응답이 없을 때(요청 실패·지연)의 신선도: 마지막으로 타임스탬프가 증가한 뒤 경과 시간으로만 본다. */
      check: function (nowMs) {
        if (st.lastAdvanceAt === null) return { freshness: 'UNKNOWN', frozenMs: null };
        var f = nowMs - st.lastAdvanceAt;
        if (f > fresh.maxFrozenMs) { st.pinOverCount = 0; st.pinLatched = false; }
        return { freshness: f > fresh.maxFrozenMs ? 'STALE' : 'PENDING', frozenMs: f };
      },
      invalidCount: function () { return st.invalid; },
      update: function (model, receivedAtMs) {
        var h = model.hwinfo;
        var out = { freshness: 'UNKNOWN', ageMs: null, frozenMs: null, reasons: [], newMeasurement: false, pinAlert: false, pinOverCount: 0 };
        if (!h.ordered || h.timestampMs === null || (st.lastTs !== null && h.timestampMs < st.lastTs)) {
          st.invalid++;
          out.freshness = 'INVALID';
          out.reasons.push('타임스탬프 순서 오류(RS<=TS<=RE 위반 또는 역행) — 프레임 폐기');
          return out;
        }
        if (st.lastTs === null || h.timestampMs > st.lastTs) {
          out.newMeasurement = true;
          st.lastTs = h.timestampMs;
          st.lastAdvanceAt = receivedAtMs;
        }
        out.frozenMs = receivedAtMs - st.lastAdvanceAt;
        if (st.offsetMs !== null) out.ageMs = round(receivedAtMs + st.offsetMs - h.timestampMs, 0);
        var stale = false;
        if (out.frozenMs > fresh.maxFrozenMs) { stale = true; out.reasons.push('HWiNFO 타임스탬프가 ' + out.frozenMs + ' ms 동안 그대로'); }
        if (out.ageMs !== null && out.ageMs > fresh.maxAgeMs) { stale = true; out.reasons.push('측정 후 ' + out.ageMs + ' ms 경과'); }
        out.freshness = stale ? 'STALE' : (out.ageMs === null ? 'FRESH_BY_PROGRESS' : 'FRESH');

        // 핀 래치: 6핀이 모두 있든 없든 '측정된' 핀이 기준 이상이면 센다(숨기지 않음). 새 측정만 센다. STALE·ABSENT면 해제.
        var wv = model.wireview;
        if (stale || !wv.present || wv.presentPins === 0) { st.pinOverCount = 0; st.pinLatched = false; }
        else if (out.newMeasurement) {
          if (wv.anyPinOver) { st.pinOverCount = Math.min(th.pinLatchReadings, st.pinOverCount + 1); if (st.pinOverCount >= th.pinLatchReadings) st.pinLatched = true; }
          else { st.pinOverCount = 0; st.pinLatched = false; }
        }
        out.pinAlert = st.pinLatched;
        out.pinOverCount = st.pinOverCount;
        return out;
      }
    };
  }

  /** 표시용 요약: Stage 1과 같은 상태 문구, WireView 상태(INCOMPLETE는 OK가 아님). */
  function summarize(model, tracked) {
    var gpuHot = model.gpus.some(function (g) { return g.hot === true; });
    var wv = model.wireview;
    var wvStatus = tracked.freshness === 'STALE' || tracked.freshness === 'INVALID' ? tracked.freshness : !wv.present ? 'N/A' : wv.completeness === 'INCOMPLETE' ? 'INCOMPLETE (' + wv.presentPins + '/6)' : tracked.pinAlert ? '핀 불균형 주의' : 'OK';
    var status = tracked.freshness === 'STALE' ? 'STALE' : tracked.freshness === 'INVALID' ? 'INVALID'
      : tracked.pinAlert && gpuHot ? '핀 불균형 · GPU 온도 주의' : tracked.pinAlert ? '핀 불균형 주의' : gpuHot ? 'GPU 온도 주의' : 'ONLINE';
    return { source: model.source, status: status, wireViewStatus: wvStatus, gpuPowerText: model.gpuPower.state === 'COMPLETE' ? model.gpuPower.totalW + ' W' : model.gpuPower.state === 'PARTIAL' ? '일부 미확인' : 'N/A' };
  }

  /**
   * G2 기준(config/gates.json)으로 한 프레임을 평가한다. 단위 불일치는 '그 항목이 끝내 채워지지 않은 경우'만 실패로 센다
   * (예: 같은 이름의 % 리딩이 있어도 W 리딩이 채택되면 통과, 기록은 남김).
   * verdict: LIVE_CAPTURE에서만 PASS/FAIL, 그 밖의 출처는 기준 충족 여부와 무관하게 UNVERIFIED.
   */
  function evaluateG2(model, gates) {
    var G = gates.G2, checks = [];
    function add(name, value, limit, pass) { checks.push({ name: name, value: value, limit: limit, pass: pass }); }
    var res = model.mapping.resolved;
    var blocking = model.mapping.unitMismatches.filter(function (m) { return res[m.item] === null || res[m.item] === undefined; });
    add('readToSdbMappingPct', model.mapping.mappingPct, '>= ' + G.readToSdbMappingPctMin, model.mapping.mappingPct >= G.readToSdbMappingPctMin);
    add('blockingUnitMismatches', blocking.length, '<= ' + G.unitMismatchesMax, blocking.length <= G.unitMismatchesMax);
    add('decimalCommaSuspects', model.mapping.decimalCommaSuspectCount, '<= ' + G.decimalCommaSuspectsMax, model.mapping.decimalCommaSuspectCount <= G.decimalCommaSuspectsMax);
    add('gpuCount', model.gpus.length, '== ' + G.expectedGpuCount, model.gpus.length === G.expectedGpuCount);
    var cpuField = { tctl: 'tctlC', usage: 'usagePct', packagePower: 'packagePowerW' };
    var gpuField = { coreTemp: 'coreTempC', power: 'powerW', load: 'loadPct', hotspotTemp: 'hotspotC', memJunctionTemp: 'memJunctionC', vramUsed: 'vramUsedMB', clock: 'clockMHz' };
    G.requiredCpu.forEach(function (k) { var v = model.cpu[cpuField[k]]; add('cpu.' + k, v, 'present', v !== null); });
    model.gpus.forEach(function (g) {
      G.requiredPerGpu.forEach(function (k) { var v = g[gpuField[k]]; add('gpu[' + g.index + '].' + k, v, 'present', v !== null); });
    });
    G.requiredRam.forEach(function (k) { var v = model.ram[k]; add('ram.' + k, v, 'present', v !== null); });
    var info = {};
    G.informational.forEach(function (k) {
      var parts = k.split('.'), grp = parts[0], f = parts[1];
      if (grp === 'cpu') info[k] = model.cpu[cpuField[f]] !== null;
      else if (grp === 'gpu') info[k] = model.gpus.map(function (g) { return g[gpuField[f]] !== null; });
      else if (grp === 'dimm' || grp === 'nvme') info[k] = model[grp === 'dimm' ? 'dimms' : 'nvme'].map(function (d) { return d[f] !== null; });
    });
    var met = checks.every(function (c) { return c.pass; });
    return {
      gate: 'G2', source: model.source, criteriaMet: met,
      verdict: model.source === 'LIVE_CAPTURE' ? (met ? 'PASS' : 'FAIL') : 'UNVERIFIED',
      checks: checks, blockingUnitMismatches: blocking, informational: info
    };
  }

  return { evaluateG2: evaluateG2, validateSetting: validateSetting, limitsOf: limitsOf, SOURCES: SOURCES, TYPE_NAMES: TYPE_NAMES, SDB_META_KEYS: Object.keys(SDB_META_KEYS), parseValue: parseValue, parseRead: parseRead, parseSdb: parseSdb, normUnit: normUnit, mapFrame: mapFrame, createTracker: createTracker, summarize: summarize,
    checkRules: checkRules, classifyDrive: classifyDrive, BUS_NAMES: BUS_NAMES };
});
