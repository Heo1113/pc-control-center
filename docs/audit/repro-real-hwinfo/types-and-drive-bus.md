# 센서 타입 검증과 NVMe 드라이브 버스 판정 (실행 17 재현 결함 수정)

Codex의 실행 17(3847c29) 실기 재대조(HWiNFO 8.61-6135, 2026-12-07)는 실제 30초 대조를 통과했습니다. 다만 합성 입력(`alias-cases.json`)으로 두 결함이 재현되었습니다. 한국어 매핑, CPU Enhanced 그룹 결합, IRON-02 처리, 경로 처리는 다시 설계하지 않았습니다. 이번 변경은 아래 두 가지뿐입니다.

1. **센서 타입:**
   - 문자열 eType을 eType 누락과 같게 취급했습니다.
   - type 키가 없는 리딩을 받아들였습니다.
   - type 키 4(CURRENT)에 단위가 W인 리딩을 패키지 전력으로 받아들였습니다.
   - type 검사는 별칭(현지화 이름) 결합에만 걸려 있었고, 정확한 이름 매칭에는 걸리지 않았습니다.
2. **NVMe 집계:** S.M.A.R.T. 그룹이면 모두 NVMe로 셌습니다. 그래서 NVMe 43 °C와 SATA 65 °C가 함께 있으면 "NVMe 65 °C / OK"가 되었습니다.

## 1. 센서 타입

### 근거
- **공식 HWiNFO_REST_API_SKILL.md (malikm/HWiNFO@97f5d5d):**
  - type 키는 0 NONE, 1 TEMP, 2 VOLT, 3 FAN, 4 CURRENT, 5 POWER, 6 CLOCK, 7 USAGE, 8 OTHER입니다.
  - read에서 type은 항상 트리의 한 단계이고 그 아래에는 `Value`만 있습니다. type 단계가 없는 리딩은 명세에 없습니다.
  - SDB의 `tReadingType`은 `{eType, eTypeUnion}`입니다. eType 이름은 type 키 이름과 같지만, 명세는 둘이 같은 열거형이라고 쓰지 않습니다. eType을 생략할 수 있는지도 쓰지 않습니다.
  - 단위는 리딩마다 있습니다. type과 단위의 관계는 명세에 없습니다.
- **실측 (12-05·12-07 6135 한국어, `sdb-types.json`):**

  | 리딩 | type 키 | eType | 단위 |
  |---|---|---|---|
  | Tctl | 1 | 1 | °C |
  | CPU 패키지 전력 | 5 | 5 | W |
  | CPU PPT | 5 | 5 | W |
  | 디스크 온도 | 1 | 1 | °C |

  실측 응답에는 모두 eType이 있었습니다.
- **기존 픽스처:** `synthetic_*`과 `real_*`가 모두 위와 같은 type입니다.

### 판정 (JS `assets/iron-model.js` = C# `poc/src/IronModel.cs`, Stage 2가 같은 C# 파일을 컴파일)
허용 type이 있는 규칙은 세 개입니다: `cpu.tctl` [1], `cpu.packagePower` [5], `nvme.temp` [1]. 이 규칙에는 아래 검사를 순서대로 적용합니다. 정확한 이름 매칭과 별칭 결합에 모두 같은 검사가 걸립니다. 별칭 결합 조건에서는 eType 비교를 뺐습니다.

| 순서 | 조건 | 상태 |
|---|---|---|
| 1 | read type 키가 없음 (type 단계 없이 `Value`) | `TYPE_MISSING` |
| 2 | type 키가 허용 목록 밖 (예: 패키지 전력이 4) | `TYPE_MISMATCH` |
| 3 | SDB eType이 있지만 0 이상의 정수가 아님 (문자열 "5", 1.5, null, true) | `TYPE_INVALID` |
| 4 | eType이 정수이지만 type 키와 다름 | `TYPE_MISMATCH` |
| 5 | 단위가 규칙과 다름 | `UNIT_MISMATCH` |

- 모든 상태는 N/A입니다. typed 규칙의 `UNIT_MISMATCH` 사유에는 "type 5(POWER) 허용 단위 W"처럼 허용 단위를 덧붙입니다.
- `typeCheck.typeUnits`는 type별 허용 단위 표입니다(1: °C/°F, 2: V, 3: RPM, 4: A, 5: W, 6: MHz, 7: %). 명세에 type과 단위의 관계가 없으므로 이 표는 IRON의 규칙입니다.
- `checkRules`/`CheckRules`는 typed 규칙의 단위가 이 표를 벗어나면 설정 오류로 냅니다. Stage 2 시험에서 오류 0개입니다.

### eType 누락은 받아들입니다 (호환) — 근거
- **누락의 정의:** `tReadingType`이 없거나, 그 안에 `eType` 키가 없는 경우입니다. eType 값이 있지만 형식이 잘못된 경우(문자열·소수·null)는 누락이 아니라 `TYPE_INVALID`입니다.
- **받아들이는 이유:**
  1. 명세는 eType 생략이 가능한지 말하지 않습니다.
  2. read의 type 키는 명세상 항상 있고, 같은 분류를 이미 담습니다.
- **판정 방법:** type 키만으로 판정합니다(허용 목록과 단위 검사는 그대로 적용). 사유에는 "SDB eType 없음 — type 키 5(POWER)로 판정(호환)"을 남깁니다.
- **실측 통과와의 관계:** 실측 응답은 모두 eType을 냈습니다. 그래서 실측 통과는 이 허용에 기대지 않습니다.

## 2. NVMe 드라이브 버스

### 조사
- HWiNFO REST에는 드라이브의 버스, 일련번호 필드, 언어와 무관한 장치 식별자가 없습니다. 드라이브 그룹 이름만 있고, 형식은 "S.M.A.R.T.: <모델> [C:]"입니다. 실측에서 확인한 형식은 `S.M.A.R.T.: <모델> [C:]`과 `[G:]`입니다.
- 모델명으로는 버스를 알 수 없습니다. 12-05 실측의 두 번째 NVMe(G:)는 모델명에 "NVMe"가 없습니다(픽스처에서는 "SSD B 1TB"로 바꿈).
- **Windows 쪽 정보** (IOCTL과 SetupAPI, 관리자 권한 불필요, 디스크를 액세스 권한 0으로 열어 질의만 함):
  - `IOCTL_STORAGE_QUERY_PROPERTY`(StorageDeviceProperty): 제품 ID, 일련번호, `STORAGE_BUS_TYPE`(NVMe = 17, SATA = 11, USB = 7, RAID = 8, SCSI = 1, SAS = 10 …).
  - `IOCTL_STORAGE_GET_DEVICE_NUMBER`: 디스크 번호.
  - `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`: 드라이브 문자별로, 그 볼륨이 놓인 디스크 번호.
  - `SPDRP_FRIENDLYNAME`: PnP 이름.

### 대응 방법 (`classifyDrive`, JS = C#)
HWiNFO 그룹을 Windows 디스크에 아래 순서로 대응시킵니다.

1. **일련번호:** 그룹 이름의 괄호 안 문자열이 어떤 디스크의 일련번호와 정확히 같으면(대소문자 무시) 그 디스크입니다.
2. **드라이브 문자:** 그룹에 적힌 문자를 모두 가진 디스크가 정확히 하나이고, 모델명도 같아야 합니다.
   - 모델명 비교는 정규화한 뒤 같거나, Windows 이름이 잘린 경우에 한해 12자 이상의 앞부분이 일치해야 합니다.
   - 그런 디스크가 0개이거나 여러 개이거나 모델명이 다르면 `UNCONFIRMED`입니다.
3. **모델명:** 같은 모델(또는 PnP 이름)의 디스크가 정확히 하나일 때만 그 디스크입니다.

**대응된 디스크의 버스에 따른 판정:**

| 버스 | 분류 | 집계 |
|---|---|---|
| 17 (NVMe) | `NVME` | 기본 온도를 최대값에 넣음 |
| SATA·ATA·SAS·SD 등 다른 버스로 확실함 | `NOT_NVME` | 넣지 않음 |
| USB, RAID, SCSI, Unknown, Storage Spaces | `BUS_UNCONFIRMED` | 넣지 않음, 사유 기록 (컨트롤러나 외장 케이스 뒤의 실제 프로토콜을 알 수 없음) |
| 디스크 목록이 없거나 읽지 못함 | `BUS_UNCONFIRMED` | 넣지 않음, 사유 기록 |

- 모델명에 "NVMe"가 있는지는 보지 않습니다.
- 보조 온도 센서(디스크 온도 2·3)는 예전처럼 NVMe 판정과 상관없이 최대값에 넣지 않습니다.
- **기록:**
  - 모델 출력 `drives`: 그룹, 분류, 디스크 번호, 버스, 근거, 사유. 일련번호는 넣지 않습니다.
  - probe.json: `hwinfoDrives`와 `diskList`(일련번호 없음), `diskListError`.
  - summary.md: 위 내용을 표시합니다.

### 공급 경계와 캐시
- **경계:**
  - 모델은 디스크 목록을 입력으로만 받습니다: JS `opts.drives`, C# `DiskInventory`.
  - Windows 조회는 Stage 2의 `Windows/DiskInventoryReader`만 합니다. P/Invoke로 구현했고 새 NuGet 패키지는 없습니다.
  - RC3 브라우저와 오프라인 JSON 경로에는 디스크 목록이 없습니다. 그래서 그 경로의 NVMe 값은 N/A(`BUS_UNCONFIRMED`)입니다.
- **캐시 (`DiskInventoryCache`, RC3.5에서 고침):**
  - 자세한 규칙과 수정 전후 재현은 `disk-cache-freshness.md`에 있습니다.
  - 같은 드라이브 그룹이어도 60초(TTL)가 지나면 다시 읽습니다.
  - 그룹이 바뀌거나 Windows가 장치 변경·절전 복귀를 알리면 다시 읽습니다(직전 읽기와 최소 5초 간격). 기다리는 동안에는 이전 목록을 쓰지 않습니다.
  - 실패했거나 일부 디스크를 질의하지 못한 목록이면 어떤 드라이브도 NVMe로 세지 않고 15초 뒤 다시 읽습니다.
  - 드라이브 그룹이 없으면 읽지 않습니다. 읽은 횟수는 `stats.HwInfo.DiskListReads`, 나이·결과·사유는 탐침의 `diskCache`에 남습니다.

## alias-cases.json 재현 사례 → 회귀 픽스처

`stage2-rc3/tools/make_real_fixtures.py`가 만드는 비식별 픽스처입니다. 드라이브 이름과 일련번호는 가짜입니다.

| alias-cases | 픽스처 | 3847c29 (Tctl / 패키지 / NVMe) | 수정 후 | 상태 |
|---|---|---|---|---|
| matching | `real_ko` | 42.9 / 30 / 43 | 42.9 / 30 / 43 | OK |
| missing | `type_etype_missing` | 42.9 / 30 / 43 | 42.9 / 30 / 43 (호환 사유) | OK |
| mismatching | `type_etype_mismatch` | 42.9 / N/A / 38 (정확한 이름만 통과, 불일치) | N/A / N/A / 38 | TYPE_MISMATCH |
| differentPathType | `type_key_differs` | N/A / N/A / 38 | N/A / N/A / 38 | NOT_IN_SDB · NO_CANDIDATE |
| wrongUnit | `real_ko_unit_mismatch` | 42.9 / N/A / 38 | 42.9 / N/A / 38 | UNIT_MISMATCH |
| malformedStringEType | `type_etype_string` | 42.9 / 30 / 43 | N/A / N/A / 38 | TYPE_INVALID |
| noTypeKey | `type_no_type_key` | 42.9 / 30 / 43 | N/A / N/A / 38 | TYPE_MISSING |
| sameUnexpectedTypeKey | `type_unexpected_key` | 42.9 / 30 / 43 | N/A / N/A / 38 | TYPE_MISMATCH |
| sameUnexpectedTypeKeyAndEType | `type_unexpected_key_etype` | 42.9 / 30 / 43 | N/A / N/A / 38 | TYPE_MISMATCH |
| mixedBusDriveMaximum | `bus_nvme_sata` | 42.9 / 30 / **65** | 42.9 / 30 / **43** | OK, SATA는 NOT_NVME |

type 픽스처에서 NVMe가 38인 이유: 드라이브 A의 기본 온도에도 같은 type 결함을 넣었기 때문입니다. 그래서 드라이브 A는 제외되고 드라이브 B(정상, 38)만 남습니다.

추가 픽스처의 NVMe 최대 기본 온도:

| 픽스처 | 내용 | 3847c29 | 수정 후 |
|---|---|---|---|
| `type_etype_float_null` | eType 1.5 / null / true | 42.9 / 30 / 43 | N/A / N/A / 38 (TYPE_INVALID) |
| `bus_sata_only` | SATA만 있음 | 65 | N/A (NOT_NVME) |
| `bus_no_inventory` / `bus_inventory_error` | 디스크 목록 없음 / 읽기 실패 | 43 (확인 없이 셈) | N/A (BUS_UNCONFIRMED) |
| `bus_same_model_letters` | 같은 모델의 NVMe와 USB(60), 드라이브 문자로 구분 | 60 | 43 |
| `bus_same_model_serial` | 같은 모델, 괄호 안 일련번호로 구분 | 60 | 43 |
| `bus_same_model_no_letter` | 같은 모델 둘, 문자·일련번호 없음 | 43 | N/A (모호) |
| `bus_no_letter` | 드라이브 문자 없는 NVMe (모델이 유일) | 47 | 47 |
| `bus_multi_partition` | C:·E:가 한 NVMe 디스크, SATA D: 65 | 65 | 43 |
| `bus_usb_raid_unknown` | USB 55, RAID 70, Unknown 72, SCSI 74 | 74 | 43 |
| `bus_letter_model_mismatch` | 문자는 맞지만 모델이 다름 | 43 | N/A |
| `bus_letters_span` | 한 문자가 디스크 둘에 걸침 | 43 | N/A |
| `bus_truncated_name` | Windows 제품명이 16자로 잘림. 문자가 있으면 인정, 문자 없는 같은 이름(60)은 제외 | 60 | 43 |
| `bus_three_nvme` | NVMe 셋, 보조 센서 51·46·70 | 45 | 45 |

12-05 실측 원응답 140개 재생(`real_ko_replay_v1.json`, 장치 목록 = 실측 두 NVMe):
- 140/140 프레임에서 NVMe 최대 기본 온도 43, 두 드라이브 모두 NVME입니다.
- Tctl과 패키지 전력은 원값(소수 첫째 자리 반올림)과 같습니다.
- 수정 전과 후의 결과가 같습니다.
- Codex가 대조한 Stage 2 원응답 30개는 증거에 없습니다(타임스탬프 겹침 0). 그래서 같은 실측의 REST 표본 140개 전체를 재생했습니다.

## 시험

- **JS (`tests/js/model.test.js`):** 25개 통과. checkRules, eType 누락·형식 오류, 정확·별칭 결합, NVMe+SATA, 확인 불가 버스, 같은 모델·문자 없음·파티션·일련번호·NVMe 셋, 140개 재생.
- **C# PoC selftest:** 픽스처 40개 모두 JS 기대값과 SAME.
- **Python 적합성 (`test_rc3_conformance`):** 러너 디스크 픽스처 도구 시험을 추가했습니다(SAS 둘, 문자 없는 NVMe, USB → 43).
- **Stage 2 (`SensorTypeAndDriveBusTests`):**
  - 운영 클라이언트(HwInfoRestSource)가 매니페스트의 모든 픽스처에서 JS 기대값과 같은 세 값과 상태를 냅니다.
  - type 6종, eType 호환, NVMe+SATA, SATA만, 모호 5종, 장치 구분 7종, 캐시 3종, 140개 재생, CheckRules.
  - Stage 2는 130개 모두 통과했고, App 104개와 ProcessIdentity 46개(7개 건너뜀)도 통과했습니다.
- **Windows 러너, 실제 Iron.App.exe (`tools/ci/Test-RealSensorMapping.ps1`):**
  - 기대값은 JS 참조 모델에 러너의 CIM 디스크 목록(`tools/ci/Get-WindowsDiskList.ps1`, IRON과 독립된 출처)을 넣어 만듭니다.
  - `runner_disks`는 러너의 실제 디스크마다 그룹을 하나씩 만든 픽스처입니다. 기본 온도는 NVMe 43·41…, 그 밖의 디스크 65·66…, 보조 센서 75·74입니다.
  - 확인 항목:
    - IRON이 읽은 디스크 목록이 CIM과 같은지(버스, 드라이브 문자).
    - 그룹별 분류가 JS와 같은지.
    - NVMe가 65 미만이거나 N/A인지.
    - type 픽스처 세 개를 실제 탐침에서도 확인합니다.
  - 러너 VM마다 디스크 구성이 다릅니다(실행 18: 한 작업은 NVMe 둘, 다른 작업은 SAS 둘). 그래서 64 MB VHDX를 드라이브 문자와 함께 붙여, NVMe가 아닌 것이 확실한 디스크(버스 15 File Backed Virtual, 65 °C)를 항상 하나 둡니다(`tools/ci/Mount-TestDisk.ps1`, GitHub Actions에서만 실행).
  - 3847c29와 a103abb는 같은 시험에 보고용으로만 돌립니다.
- **`Check-Stage2Probe.ps1`:** 관리자와 일반 사용자의 탐침에서 디스크 목록을 읽었는지, 읽은 횟수가 2 + (탐침 초 ÷ 60) 이하인지, 쓰는 목록이 60초 미만인지(RC3.5), CIM과 같은지 확인합니다. 모의 HWiNFO 픽스처의 드라이브("Samsung SSD 990 PRO 2TB", 문자 없음)는 이 PC에 그 NVMe 디스크가 하나 있을 때만 48입니다. 없으면 N/A입니다.

## CI 실행 20 (e078c35, 47732128470)

키트: `IRON-Stage2-Verification-Kit` id 16022741141, Iron.App.exe SHA-256 d4f9c6f9d54a22ce41d27e907dd76ad75611275e237ba8cb012f37f6ead4fa6d. IRON-12 시험에서 체크아웃 세 곳의 해시가 같았습니다.

**실제 Iron.App.exe 탐침, 재감사 작업의 러너:** 디스크는 CIM 기준 #0 "Virtual_Disk NVME Premium" 버스 17 [C], #1 "Microsoft NVMe Direct Disk v2" 버스 17 [D], #2 시험용 VHDX "Msft Virtual Disk" 버스 15 [V]였습니다.

| 픽스처 | 3847c29 (보고용) | 이 브랜치 (필수) |
|---|---|---|
| `runner_disks` (NVMe 43·41, VHDX 65) | 42.9 / 30 / **65** — VHDX를 NVMe로 셈 | 42.9 / 30 / **43** — VHDX는 NOT_NVME(File Backed Virtual) |
| `real_ko`, `real_ko_enhanced_first` (사용자 드라이브 C:·G:는 이 러너에 없음) | 42.9 / 30 / 43 | 42.9 / 30 / N/A (BUS_UNCONFIRMED) |
| `type_etype_string`, `type_no_type_key`, `type_unexpected_key` | 42.9 / 30 / 43 | N/A / N/A / N/A (TYPE_INVALID, TYPE_MISSING, TYPE_MISMATCH) |
| 확인 항목 합계 | 26 통과 / 42 실패 | **69 통과 / 0 실패** |

- 모든 실행에서 IRON이 읽은 디스크 목록(번호, 버스, 드라이브 문자)이 CIM과 같았습니다.
- 그룹별 분류가 JS 참조와 같았습니다.
- 디스크 목록은 탐침마다 1회만 읽었습니다.
- **같은 실행의 다른 작업:** 메인 Windows 작업의 관리자 탐침과, 일반 사용자 탐침(elevated=False)에서 모두 디스크 목록을 1회, 오류 없이 읽었고 CIM과 같았습니다. 모의 픽스처 드라이브는 이 PC에 없어서 NVMe N/A(BUS_UNCONFIRMED)였습니다. 실행 18의 메인 작업 러너는 SAS 디스크 둘이었고, 결과는 같았습니다.
- **유지 확인 (7개 작업 모두 성공):**
  - HWiNFO 조합 시험 34/0
  - IRON-08 경합 20/20
  - Stage 1 화면 회귀
  - 20분 창 연속 실행
  - 자원 사용 비교
- **실행 19의 시험 결함과 수정:**
  - 결함: 시험용 디스크를 붙이면서 같은 세션에 Storage 모듈이 올라가 CIM BusType이 문자열("NVMe")로 바뀌었습니다. 그 결과 CIM 목록 읽기가 실패했는데, 비교를 건너뛰는 바람에 통과처럼 보였습니다.
  - 수정 1: 원시 CIM 값(`CimInstanceProperties`)을 읽습니다.
  - 수정 2: 아래 경우를 모두 필수 실패로 바꿨습니다(실행 20).
    - CIM 목록이 없음
    - `runner_disks`의 디스크별 그룹이 맞지 않음
    - NOT_NVME 디스크가 없음

## 남은 한계 (사실 그대로)

- **Windows 이름 대조:** 실제 사용자 PC에서 Windows 장치 이름 문자열과 HWiNFO 그룹 이름이 어떻게 대응하는지는 아직 확인하지 못했습니다.
  - 특히 SATA 디스크는 SCSI 변환 때문에 제품명이 잘리거나 앞에 "ATA"가 붙을 수 있습니다.
  - 드라이브 문자가 있으면 문자와 앞부분 일치로 대응합니다. 문자가 없는 SATA는 이름이 다르면 `BUS_UNCONFIRMED`(N/A)로 남고, 잘못 세지는 않습니다.
  - 사용자 PC 키트의 summary.md에서 그룹별 분류와 사유를 확인해야 합니다.
- **NVMe로 세지 않는 경우:** RAID 또는 Intel VMD 뒤의 NVMe, USB 외장 케이스 안의 NVMe, SCSI로 보고되는 NVMe는 실제로 NVMe라도 세지 않습니다(사유 표시). 버스를 확인할 수 없는 장치를 NVMe로 추정하지 않는다는 요구에 따른 것입니다.
- **러너의 시험 범위:** GitHub 러너의 디스크 구성은 작업마다 다릅니다. 시험용 VHDX로 "NVMe가 아닌 디스크를 세지 않음"은 매번 실제 exe에서 확인합니다. 러너에 NVMe 디스크가 없으면 실제 exe에서는 NVMe N/A까지만 확인되고, 43이 흐르는 경로는 단위 시험이 맡습니다. 실행 20의 재감사 작업 러너에는 NVMe가 있어서 실제 exe로 43까지 확인했습니다. 실제 SATA 디스크(버스 11)는 러너에 없어서 단위 시험과 픽스처로만 확인했습니다.
- **사용자 PC 재확인:** WireView 실측, 12시간 연속 실행, BIOS 관련 항목은 이번에도 실행하지 않았습니다.
