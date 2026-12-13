# IRON 단독 실사용 후보 — 사용자 PC 최종 검증 절차

이 키트는 사용자 PC에서 직접 실행합니다. 모든 단계는 **읽기 전용**이며, 다음은 하지 않습니다.
- 관리자 권한 요구, 드라이버 설치, 레지스트리·시작 프로그램·작업 스케줄러 등록
- HID·USB·COM 포트 열기(FLUX PRO 송신 없음, WireView 포트 접근 없음), 다른 프로세스 종료
- iUnity 서비스·WireView2 공식 프로그램·HWiNFO 설정 변경 (HWiNFO 설정은 4단계에서 사용자가 직접 판단)

IRON이 쓰는 파일은 두 가지뿐입니다.
- 설정 파일 `%LOCALAPPDATA%\IRON\settings.json` (설정을 바꿨을 때만 생김. 지우면 기본값으로 돌아감)
- 이 키트의 `results\` 폴더 (탐침·연속 실행 기록)

## 0. 준비

1. 키트를 격리 폴더에 풉니다. 예: `C:\IRON\Standalone`
2. `SHA256SUMS.txt`와 파일 해시를 비교합니다.
   ```powershell
   Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
   Set-Location -LiteralPath 'C:\IRON\Standalone'
   Get-FileHash -LiteralPath .\IRON\Iron.App.exe -Algorithm SHA256
   ```
3. 구성

| 경로 | 내용 |
|---|---|
| `IRON\Iron.App.exe` | 단일 파일 실행본(.NET 설치 불필요). **기본이 실측 데이터** |
| `IRON\IRON_실측_사용법.md`, `BUILD-INFO.txt` | 사용법, 빌드 커밋·SDK |
| `scripts\` | 탐침·12시간 실행·분석·결과 묶음 스크립트 |
| `results\` | 결과 저장 폴더 |

## 1. 첫 실행과 화면 확인 (약 10분)

```powershell
.\IRON\Iron.App.exe
```

| 항목 | 확인 기준 |
|---|---|
| 기본 모드 | 제목 표시줄에 "모의 데이터" 배지가 **없음**. 상태 표시가 `정상`(또는 이유가 있는 상태) |
| 탭 | `개요 · 프로세스 · 설정` 3개. 전력·외부 장치 탭과 WireView 6핀 패널, FLUX PRO 줄이 **보이지 않음** |
| GPU 카드 | RTX 5080, RTX 5060 Ti 두 장이 나란히. 사용률·VRAM(사용/총량)·온도·전력 값이 NVIDIA 앱 또는 작업 관리자와 같은 범위 |
| CPU 칸 | 사용률. 온도는 HWiNFO REST가 켜져 있으면 값, 꺼져 있으면 `온도 N/A` (추정값이 나오면 안 됨) |
| SSD 칸 | NVMe 온도. 출처가 "Windows 저장장치 드라이버"이면 HWiNFO 없이 읽힌 것(툴팁·설정 › 진단에서 확인). 읽을 수 없으면 `N/A` |
| RAM 칸 | `사용 / 128 GB` |
| VRAM 프로세스 표 | 이름·아이콘·GPU 칩·전용/공유 VRAM. 아래 `외 n개 프로세스` → `전체 보기`로 프로세스 탭 이동 |
| 최근 60초 | 사용률/온도, VRAM/전력 전환. GPU별 색·선 모양 |
| 절반 폭(◧) | 4K 175 % 절반 폭에서 잘림·겹침 없음. 창을 더 좁혀도(약 720 DIP까지) 가로 스크롤 없음 |
| 트레이 | ✕ → 트레이로 숨김, 첫 회만 안내 풍선. 트레이 팝업에 GPU별 온도·사용률·VRAM, CPU·RAM, VRAM 최다 프로세스. 메뉴 `IRON 열기 · 트레이 팝업 · 완전 종료` |
| 트레이 복귀 배치 | ◧ 절반, 손으로 바꾼 크기·위치, Win+← 스냅, 최대화 상태에서 각각 트레이로 숨겼다가 `IRON 열기` → 숨기기 전과 같은 위치·크기·최대화 상태로 돌아옴 |
| 진단 요약 | 설정 › 진단 맨 위 요약 글이 출처별 줄과 같은 상태(시작 직후 `연결 중`이 계속 남지 않음) |
| 설정 저장 | 설정에서 GPU 온도 기준을 바꾸고 `완전 종료` → 다시 실행 → 값 유지 |
| 진단 | 설정 › 진단 · 데이터 출처: NVML·Windows·WDDM·HWiNFO·NVMe 온도의 상태가 보임 |

전체 화면과 절반 화면을 각각 캡처해 `results\`에 넣어 주세요.

## 2. 실제 데이터 탐침 (30초)

```powershell
cd scripts
.\Run-IronProbe.ps1 -Seconds 30
```

`results\probe_<시각>\summary.md`와 `probe.json`에서 확인합니다.

| 항목 | 확인 기준 |
|---|---|
| 소스 상태 | NVML `Live`(GPU 2개), Windows CPU·RAM `Live`, WDDM `Live`, 식별 `Live` |
| NVMe 온도 | `nvmeTemperature.source`가 `WindowsStorageDriver`이면 HWiNFO 없이 일반 사용자 권한으로 읽힘. `disks`에 NVMe 디스크별 값 또는 이유(지원 안 함·권한 없음)가 있음 |
| 수집 주기 | `intervals`: 하드웨어 1 s, 프로세스 2 s, HWiNFO 2 s(외부 장치 끔), NVMe 10 s |
| HWiNFO | summary.md의 `HWiNFO:` 줄에 IRON REST 읽기 설정(on/off)과 HWiNFO 프로세스 실행 여부가 따로 적힘 |
| SSD 출처 | `NVMe:` 줄의 출처가 probe.json `nvmeTemperature.source`와 같음 |
| VRAM 비교 | `samples[].utc`·`gpuVram`(NVML v1, GiB)을 같은 시각의 `nvidia-smi --query-gpu=timestamp,index,memory.used,memory.reserved,memory.total --format=csv,nounits`(MiB)와 대조 |
| 민감정보 | "가려지지 않은 비밀값 후보 0개" |

## 3. HWiNFO 없이 실행 (선택, 5분)

HWiNFO를 끈 상태에서 IRON을 실행합니다. GPU·RAM·VRAM·프로세스와 (2단계에서 확인됐다면) NVMe 온도는 그대로 나오고, CPU 온도만 `온도 N/A`가 되는지 봅니다. 상태 표시는 `정상`이며 설정 › 진단에 HWiNFO가 `연결 안 됨`으로 나옵니다.

## 4. HWiNFO와 WireView 공존 (사용자 판단)

IRON은 CPU 온도(`CPU [#0]` 그룹의 Tctl/Tdie, 패키지 전력)와, NVMe를 Windows에서 못 읽을 때의 S.M.A.R.T. 디스크 온도만 HWiNFO에서 씁니다. WireView 값은 필요하지 않습니다.
- WireView2 공식 프로그램이 COM 포트를 계속 쓰도록, HWiNFO의 WireView 지원을 끄는 것을 권장합니다. 옵션의 정확한 이름·위치는 사용 중인 HWiNFO 버전에서 직접 확인해야 하며, 이 키트는 HWiNFO 설정을 바꾸지 않습니다.
- 바꾼 뒤 2단계 탐침을 다시 실행해 CPU Tctl이 `OK`, WireView는 없음, HWiNFO REST `Live`인지 확인합니다.

## 5. 12시간 연속 실행 (최종 후보에서 1회)

다른 단계가 모두 통과한 뒤 **한 번만** 실행합니다.

```powershell
.\Start-IronSoak.ps1
```

- 평소처럼 PC를 씁니다. 대부분의 시간은 트레이로 숨겨 두고, 중간에 몇 번 창을 열어 봅니다(창 표시·숨김 두 상태가 모두 기록됨).
- 12시간 뒤:
  ```powershell
  .\Analyze-SoakLog.ps1 -Csv ..\results\soak_<시각>.csv
  ```
- 판정 기준(시간당 기울기, 처음 10분 제외): 핸들 ≤ 20, GDI ≤ 1, USER ≤ 1, Private ≤ 5 MB. `전체GC후관리힙`이 평탄하면 Private 상승은 수거 시점 차이로 봅니다.
- 함께 볼 것: CPU 사용률(작업 관리자 기준 창 표시 중 < 1 %, 트레이 상태에서 더 낮음), 오류 대화상자·충돌 없음, 수면/깨우기 후 값 복귀.
- 실패하면 결과를 보내 주세요. 코드를 고친 뒤에는 짧은 확인만 하고, 12시간은 다시 최종 후보에서 1회만 합니다.

## 6. 결과 전달

```powershell
.\Collect-Results.ps1
```

공유 전에 `summary.md`의 민감정보 자체 점검과 `probe.json`의 `commandLine` 값을 직접 확인해 주세요.
