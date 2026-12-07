# HWiNFO 8.61-6135 한국어 실측 대조 — 센서 매핑 수정 전후

## 실측에서 확인된 결함 (Codex 30초 대조, 2026-12-05, a103abb)

REST는 `Live`였고 요청 31/31이 성공했지만 CPU Tctl·CPU 패키지 전력·NVMe 온도가 30/30 표본에서 비었습니다.

1. CPU 그룹: 9800X3D의 첫 그룹(`CPU [#0]: AMD Ryzen 7 9800X3D`)에는 대상 리딩이 없고 `: Enhanced` 그룹에 Tctl과 전력이 있는데, IRON은 첫 그룹만 봤습니다.
2. 이름: SDB는 영어(`CPU Package Power`, `Drive Temperature`), read는 한국어(`CPU 패키지 전력 소비`, `디스크 온도`)라 `센서|경로|type` 정확 결합이 실패해 단위를 알 수 없었습니다.

## 안정적인 식별자 확인

- HWiNFO REST 명세(`malikm/HWiNFO` `sensors/rest_api/AI/HWiNFO_REST_API_SKILL.md`): 센서·리딩은 이름으로 키를 잡고, 클라이언트는 "센서·리딩 이름(과 type)으로" 찾습니다. read에는 Unit·Tooltip·Type 필드도 ID도 없고 이름·type 키·`Value`만 있습니다. SDB의 `tSensorLocation`·`tReadingLocation`·`tReadingType`은 `eType`·`eTypeUnion`만 정의돼 있습니다. 언어와 무관한 센서·리딩 ID는 문서에 없습니다.
- 실측 증거(`sensor-map.json`): SDB와 read의 센서 그룹 이름과 type 키는 같고 리딩 이름만 달랐습니다.
- 공식 포럼 글(REST 안내, 6135 공지)은 이 실행 환경에서 접속되지 않아(DNS) 직접 읽지 못했습니다. 6135에서 ID가 추가됐는지는 확인할 수 없습니다.

결론: 안정 ID가 확인되지 않아 **실측으로 확인한 다국어 별칭 + 같은 센서 그룹 + 같은 type 키 + SDB eType + SDB 단위 검사**를 결합했습니다.

## 수정 (JS 참조 구현 `assets/iron-model.js`와 C# `poc/src/IronModel.cs` — Stage 2가 같은 C# 파일을 컴파일)

| 규칙 | 내용 |
|---|---|
| 별칭 결합 | read 이름이 SDB에 없을 때만 `mapping_rules.json` `readingAliases`(실측 확인분 4개)로 같은 센서·같은 type 키의 SDB 리딩에 결합. 표에 없는 번역은 추정하지 않고 N/A. (RC3.4: type·eType 검사는 결합 조건에서 빼고 정확 이름·별칭 모두에 같은 순서로 적용 — `types-and-drive-bus.md`) |
| CPU | `[#n]`이 같은 그룹(기본·Enhanced)을 합쳐 찾고 가장 작은 번호의 CPU만 사용. 다른 소켓 값은 섞거나 빌리지 않음. 이름은 기본 그룹 이름 |
| 패키지 전력 | `CPU Package Power`/`Package Power`만. `CPU PPT`(별도 채널)로 대신하지 않음 |
| NVMe | 기본 온도(`Drive Temperature`/`Temperature`, 한국어 `디스크 온도`)만. `2/3` 보조 온도는 최대 기본 온도에 넣지 않음. (RC3.4: Windows 디스크와 대응해 버스가 NVMe인 그룹만 — `types-and-drive-bus.md`) |
| 모호·불일치 | 같은 이름의 리딩이 다른 값이면 `AMBIGUOUS`, 단위가 다르면 `UNIT_MISMATCH` → N/A |
| 진단 | `mapping.items`에 항목마다 `OK`(exact/alias)·`NO_CANDIDATE`·`NOT_IN_SDB`·`UNIT_MISMATCH`·`AMBIGUOUS`·`NO_VALUE`와 사유. Stage 2는 `HwInfoSensorMapping`으로 세 값의 상태를 따로 내고 probe.json `hwinfoMapping`·summary.md에 기록(REST 연결 상태와 별개). probe 표본에 패키지 전력·NVMe 초당 값 추가 |

## 픽스처

`stage2-rc3/tools/make_real_fixtures.py`가 실측 증거의 대상 리딩만으로 비식별 픽스처(`real_ko`)와 변형 9개를 만듭니다(드라이브 이름 변경, 기본 CPU 그룹 리딩은 자리표시, WireView 없음 — 실측 때 서버 필터로 제외). 값은 실측 첫 표본: Tctl 42.9, 패키지 29.998 W(PPT 30.108), 드라이브 A 43/51/43, 드라이브 B 38/38/46 °C.

## 세 값 대조 (JS 참조 구현, 같은 결과를 C# selftest가 17개 픽스처 모두 SAME으로 확인)

수정 전(a103abb 규칙):

```
real_en                        tctl null  pkg null  nvmeMax 43
real_ko                        tctl null  pkg null  nvmeMax null
real_ko_cpu0_missing           tctl null  pkg null  nvmeMax null
real_ko_duplicate_same         tctl 42.9  pkg null  nvmeMax null
real_ko_duplicate_tctl         tctl 47.5  pkg null  nvmeMax null
real_ko_enhanced_first         tctl 42.9  pkg 30.1  nvmeMax null
real_ko_nvme_secondary_only    tctl null  pkg null  nvmeMax null
real_ko_two_cpus               tctl null  pkg null  nvmeMax null
real_ko_unit_mismatch          tctl null  pkg null  nvmeMax null
real_ko_unknown_alias          tctl null  pkg null  nvmeMax null
```

수정 후:

```
real_en                        tctl 42.9  pkg 30    nvmeMax 43
real_ko                        tctl 42.9  pkg 30    nvmeMax 43
real_ko_cpu0_missing           tctl null  pkg null  nvmeMax 43
real_ko_duplicate_same         tctl 42.9  pkg 30    nvmeMax 43
real_ko_duplicate_tctl         tctl null  pkg 30    nvmeMax 43
real_ko_enhanced_first         tctl 42.9  pkg 30    nvmeMax 43
real_ko_nvme_secondary_only    tctl 42.9  pkg 30    nvmeMax 43
real_ko_two_cpus               tctl 42.9  pkg 30    nvmeMax 43
real_ko_unit_mismatch          tctl 42.9  pkg null  nvmeMax 38
real_ko_unknown_alias          tctl 42.9  pkg null  nvmeMax 43
```

| 픽스처 | 기대 | 근거 |
|---|---|---|
| real_ko / real_en / real_ko_enhanced_first | 42.9 / 30 / 43 | 실측 값. 수정 전 Enhanced 우선 순서의 30.1은 CPU PPT(다른 채널) |
| real_ko_two_cpus | 42.9 / 30 / 43 | CPU [#1]의 61 °C·90 W를 섞지 않음 |
| real_ko_cpu0_missing | N/A / N/A / 43 | CPU [#0]에 없으면 CPU [#1] 값을 빌리지 않음 |
| real_ko_duplicate_tctl | N/A / 30 / 43 | 같은 CPU 두 그룹에 Tctl 47.5와 42.9: 모호 |
| real_ko_duplicate_same | 42.9 / 30 / 43 | 같은 값 중복은 채택 |
| real_ko_unit_mismatch | 42.9 / N/A / 38 | 패키지 전력 단위 V, 드라이브 A 기본 온도 단위 % → 제외 |
| real_ko_nvme_secondary_only | 42.9 / 30 / 43 | 드라이브 B의 보조 온도 46을 기본 온도로 쓰지 않음 |
| real_ko_unknown_alias | 42.9 / N/A / 43 | 별칭 표에 없는 `CPU 패키지 전력`은 추정하지 않음 |

CI에서는 실제 Iron.App.exe `--probe-real`이 모의 HWiNFO(`--fixture-name real_ko`, `real_ko_enhanced_first`)를 읽어 a103abb(보고용)와 이 브랜치(필수: 매 표본 42.9/30/43, 세 매핑 OK)를 비교합니다(`tools/ci/Test-RealSensorMapping.ps1`).

### CI 실행 17 (3847c29, 47518174539) — 7개 작업 모두 성공

| 실프로브(모의 HWiNFO, 한국어 실측 fixture) | Tctl | 패키지 전력 | NVMe | 매핑 진단 | 판정 |
|---|---|---|---|---|---|
| a103abb · real_ko | 없음 | 없음 | 없음 | (기록 없음) | 3 통과 7 실패(보고용) |
| a103abb · real_ko_enhanced_first | 42.9 | 30.1(PPT) | 없음 | (기록 없음) | 〃 |
| 이 브랜치 · real_ko | 42.9 | 30 | 43 | OK exact / OK alias / OK alias(2/2) | 매 표본 일치(10개) |
| 이 브랜치 · real_ko_enhanced_first | 42.9 | 30 | 43 | 〃 | 12 통과 0 실패 |

REST는 전후 모두 Live, 요청 11/11 성공(연결 성공과 센서 매핑 실패가 분리되어 보임).
키트: `IRON-Stage2-Verification-Kit` id 15932266955, Iron.App.exe SHA-256 46a2b1a6bf6ba437819bd2cd5dcc6d59f0db12b98cd8019acabcc7138aafb504.

## 남은 한계

- 별칭은 이번 실측에서 확인한 4개뿐입니다. 다른 한국어 이름(예: CPU 사용량)이나 다른 언어는 실측 SDB/read로 확인한 뒤 추가해야 하며, 그 전에는 N/A와 사유가 표시됩니다.
- 기본 CPU 그룹의 실제 리딩 목록은 증거에 없어 자리표시입니다.
- 실제 HWiNFO와의 재대조(같은 30초 절차)는 실행 17(3847c29)에서 통과했습니다(Codex, 2026-12-07). WireView 실측은 사용자 PC에서 다시 해야 합니다.
- 그 재대조에서 합성 입력으로 재현된 센서 타입 결함과 SATA의 NVMe 집계 혼입은 `types-and-drive-bus.md`에서 수정했습니다.
