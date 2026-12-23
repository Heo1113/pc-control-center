# IRON Rust 이식 계획

WPF IRON(`src/Iron.App` 외 `Iron.Stage2`·`Iron.ProcessIdentity`·`PcControlCenter.GpuMemory`·`LocalAiPerf.Telemetry`)을
`rust/iron`의 네이티브 Win32 프로그램으로 옮기는 계획과 진행 상황입니다. WPF IRON은 기능이 모두 옮겨지고 사용자가
승인할 때까지 운영본으로 남습니다.

## 왜 옮기는가 (측정 근거)

사용자 PC(GPU 있음, 16 논리 프로세서)에서 `tools/memory-baseline` 키트로 잰 값입니다(2회 × 2분 중앙값, 2026-12-21).

| 대상 | Private MB | GPU 전용 MB (Dedicated Usage) |
|---|---|---|
| IRON WPF, 압축 끔 (창) | 196.8 | 42.8 |
| IRON WPF, 압축 끔 (트레이) | 83.7 | 0 |
| IRON Rust 시제품 (창) | 26.6 | 0 |
| IRON Rust 시제품 (트레이) | 26.2 | 0 |

- 시제품에는 IRON 기능의 일부만 있으므로, 같은 조건의 비교가 아닙니다. 단계마다 다시 재서 증가량을 기록합니다.
- 위 GPU 값은 `Dedicated Usage` 카운터입니다. IRON은 다른 프로세스 소유 표면을 덜 세는 `Local Usage`를 우선 쓰므로,
  측정 스크립트에 `GPU local MB` 열을 추가했습니다. WPF IRON의 실제 VRAM 사용량은 다음 측정에서 이 열로 확인합니다.

## 원칙

- 표시 규칙은 WPF IRON과 같게 옮깁니다. 읽지 못한 값은 0이 아니라 "—"/N/A(IRON-04), 프로세스 메모리는 어댑터별로
  두고 여러 GPU를 합치지 않습니다, NVML 값과 WDDM 값을 섞어 계산하지 않습니다.
- 규칙(파싱·집계·형식)은 Windows 호출 없이 모듈로 분리해 Linux에서도 시험합니다. Windows 호출부는 CI(windows-latest)에서
  빌드·스크린샷·메모리 측정으로 확인하고, GPU가 필요한 부분은 사용자 PC 측정으로 확인합니다.
- 그리기는 GDI만 씁니다(GPU 렌더링 없음). 단계마다 Private MB와 GPU 메모리를 다시 잽니다.
- 같은 세션에서 WPF IRON과 함께 실행할 수 있게 단일 인스턴스 이름(`Local\IronRust.SingleInstance`)을
  분리했습니다. 창 제목은 WPF IRON과 같습니다("IRON   /   화면 이름").

## 단계

상태는 2026-12-21 기준입니다. "코드 완료"는 Linux 시험과 Windows 대상 clippy를 통과했다는 뜻이며, 실기(GPU·장치가 있는
사용자 PC) 확인과는 다릅니다.

| 단계 | 내용 | 상태 |
|---|---|---|
| 0 | 메모리 기준선, 압축 끈 배포, Rust 시제품 | 완료 |
| 1 | WDDM 프로세스 GPU 메모리(IRON 규칙: Local/Non Local 우선, 어댑터별 분리, 목록 기준, 엔진 사용률, DXGI 이름, 수집 스레드) | 코드 완료, Windows CI 스크린샷 확인. GPU 실기 확인 전 |
| 2 | 프로세스 화면(검색 `/`·Ctrl+F, 머리글 정렬, 키보드 탐색, GPU 필터 `[` `]` `0`, 상세 패널), 프로세스 신원(서비스 호스트·COM 서러게이트·실행기 판별, 명령줄 마스킹, 역할 사전), PID 재사용 구분 | 코드 완료(신원 규칙은 IRON 시험을 그대로 옮겨 통과, 프로그램 아이콘·글자 표시 포함) |
| 3 | 개요·전력·추세(GPU 클럭·전력 한도, CPU 이름, NVMe 온도·디스크 읽기, 60초 추세 `G`, 경보·상태 규칙, 진단·데이터 출처) | 코드 완료, Windows CI 스크린샷 확인 |
| 4 | 설정과 창(`settings.json` 같은 스키마, `--settings-dir`, 창 배치 순환·Ctrl+0, 닫기 동작, 트레이 팝업 `T`, CLI 옵션) | 코드 완료 |
| 5 | HWiNFO REST(RC3 규칙: CPU Tctl·패키지 전력, NVMe, WireView 핀 전류 연속 측정, 측정 시계·신선도, 루프백만) | 2026-12-22 사용자 요청으로 뺌. 빌드에 들어가지 않음(아래 "IRON과 다르게 동작하는 부분") |
| 6 | PawnIO(Ryzen Tctl·패키지 전력, DIMM 온도): `--cpu-pawnio`, `--ram-pawnio N`, `rust/iron/IRON-DIMM.cmd`(IRON-DIMM.cmd와 같은 인수) | 코드 완료, 규칙·변환 시험 통과, CI(비 Ryzen) 실행 확인. AM5 실기 확인 전 |
| 7 | Antec FLUX PRO HID 출력(iUnity 보류, 7초 신선도, 15초 재시도, 1초 하트비트), USB 연결 감지(FLUX·WireView) | 코드 완료, 가짜 장치 시험 통과. 실제 장치 확인 전 |
| 3a | 화면을 IRON과 같게(사용자 요청 "UI는 유지"): 제목줄·계기판·프로세스 표와 상세·추세 분석·트레이 팝업·설정·전력·외부 장치를 IRON의 XAML·그리기 코드(색·글꼴·여백·Metrics.Full/Compact/Narrow)대로 다시 그림 | 코드 완료, 전 화면을 CI 스크린샷으로 WPF 기준 화면과 비교함. 실기 확인 전 |
| 8 | 배포·전환(배포 스크립트 `scripts/iron-rust-publish.ps1`: 처음부터 빌드, 경로 제거, BUILD-INFO·SHA-256, 결정적 zip, CI에서 두 번 빌드해 일치 확인 / 동등성 점검표 / WPF 퇴역 여부는 사용자 결정) | 배포 스크립트 작성, 나머지 예정 |

## IRON과 다르게 동작하는 부분

- **HWiNFO를 쓰지 않음(2026-12-22 사용자 요청)**: ASRock AM5 보드에서 재시작할 때 0d로 멈추는 문제를 피하려고 HWiNFO 연결을 뺐습니다.
  CPU 온도·전력은 PawnIO, SSD 온도는 Windows 드라이버에서만 읽고, WireView 실측값은 읽는 경로가 없습니다. `--hwinfo-url off`는 기존
  스크립트를 위해 받기만 하고, 주소를 주면 오류로 끝납니다. WPF IRON은 바꾸지 않았습니다.
- **부팅할 때 켜기(2026-12-22 사용자 요청)**: IRON은 등록 기능이 없고, 이식본은 `IRON-AutoStart.cmd`(관리자 권한)로 켜고 끕니다. 프로그램을
  `C:\Program Files\IRON-Rust`로 복사하고(관리자 권한으로 켜지는 파일을 일반 권한 프로그램이 바꾸지 못하게) 작업 스케줄러에 "IRON Rust"를
  등록합니다: 이 사용자가 로그인하면 5초 뒤 가장 높은 권한으로, `IRON-DIMM.cmd`와 같은 옵션에 `--tray`를 더해 시작. 프로그램 자체는
  레지스트리·작업 스케줄러를 바꾸지 않습니다. 작업 표시줄보다 먼저 켜져도 트레이 아이콘은 표시될 때까지 다시 등록합니다.
- **Windows 종료·재시작**: ASRock FAQ 544는 AM5에서 하드웨어 모니터링 프로그램이 켜진 채 재시작하면 0d로 멈출 수 있다고 안내합니다.
  PawnIO로 읽는 IRON도 여기에 해당하므로, `WM_ENDSESSION`을 받으면 센서 스레드와 FLUX 송신을 끝낸 뒤 응답합니다. 이전 이식본에는 이
  처리가 없었습니다. CI에서 신호를 보내 스레드가 끝나는 것을 확인합니다. 사용자 보고:
  Rust 판을 켜 둔 채 재시작 정상(2026-12-22, 횟수는 기록되지 않음).
- **FLUX PRO 송신 조건**: IRON과 같게 실측 + PawnIO(`--cpu-pawnio`)일 때만 켤 수 있고, 그 밖에는 스위치가 눌리지 않으며
  "실측 모드와 --cpu-pawnio 필요"를 표시합니다(이전 이식본은 HWiNFO Tctl로도 송신했으나 IRON 규칙으로 되돌림). PawnIO 모드에서는
  IRON처럼 외부 장치 표시 설정과 관계없이 USB 장치 목록을 읽지 않습니다.
- **PawnIO 읽기 범위**: IRON은 LibreHardwareMonitorLib 0.9.6을 통해 PawnIO를 쓰고, 이식본은 같은 서명 모듈(PawnIO.Modules 0.1.6,
  LHM 0.9.6에 들어 있는 파일과 바이트 단위로 같음, `rust/iron/pawnio/`)로 같은 레지스터를 직접 읽습니다. 같은 것: 관리자 확인,
  단일 Ryzen 확인, 주기(CPU 1초/숨김 2초, DIMM 5초/숨김 15초), 값 범위, 지연 판정, 모든 문구, `Global\Access_PCI`(10 ms)와
  `Global\Access_SMBUS.HTP.Method`(2초) 공용 뮤텍스, 첫 논리 프로세서에서 읽기, SPD 허브 감지(MR11·MR0·MR1·MR5·MR6·MR26)와
  온도(MR49), DIMM이 없을 때 2.5초 간격 4회 재검색. 뺀 것(IRON 화면에 쓰이지 않음): SMU 전력표, CCD·전압 센서, 모듈 이름·타이밍·
  용량을 위한 SPD EEPROM 읽기(허브의 페이지를 바꾸는 쓰기가 따름), DDR4, Intel·Nuvoton SMBus 모듈(IRON은 Ryzen만 받고 AM5는
  DDR5만 씀). 램 도구 설명(DIMM별 온도)은 이 이식본에 도구 설명이 아직 없어 표시하지 않습니다.
- **프로세스 신원 조회 범위**: IRON은 시스템의 모든 프로세스를 식별합니다. 이 이식본은 메모리를 아끼려고 표에 나오는 프로세스
  (GPU 메모리를 쓰는 프로세스)만 식별합니다. 식별 전에는 실행 파일 이름과 "식별 중"을 보여 줍니다.
- **프로세스 아이콘·패키지 ID**: 아이콘은 IRON처럼 실행 파일의 첫 아이콘(ExtractIconEx), 없으면 셸 아이콘(SHGetFileInfo)을
  쓰고, 둘 다 없으면 실행 파일 이름의 첫 글자를 보여 줍니다. 아이콘 핸들은 최대 256개까지 실행 중 유지합니다. 패키지 이름·AUMID는
  표시 문구에 쓰이지 않아 읽지 않습니다.
- **검색**: IRON과 같게 실행 파일 이름·PID·식별 이름만 찾습니다. 이식 초기에 명령줄도 찾게 했던 것을 IRON 규칙으로 되돌렸습니다.

## 화면에서 IRON과 다른 부분

화면은 IRON의 XAML과 그리기 코드를 기준으로 GDI·GDI+로 다시 그렸습니다. CI 스크린샷(`iron-rust-ui` 산출물의 `rust/`와 `wpf/`)으로
비교하며, 확인한 차이와 아직 없는 동작은 다음과 같습니다.

- **데모 데이터**: Rust 데모는 RTX 4090/3060 "(데모)"이고 WPF 모의 데이터는 RTX 5080/5060 Ti라 숫자와 이름이 다릅니다. WireView가
  꽂힌 GPU는 IRON 모의처럼 데모에서만 GPU 00으로 두고, 실측에서는 IRON 2단계처럼 "연결 GPU 미확인"으로 둡니다.
- **접근성**: WPF는 화면 요소를 UI Automation에 자동으로 내보냅니다. Rust 판은 창마다 IAccessible 하나로 단추·행·글자를 평평한 목록으로
  내보내며(`acc.rs`), 화면 낭독기나 자동화 도구가 물을 때만 만듭니다. 키보드 포커스 위치는 알리지 않습니다.
- **글자**: WPF가 고르는 글꼴·굵기와 줄 높이를 그대로 계산합니다. SemiBold·Medium은 `Segoe UI Semibold` 같은 SemiBold 글꼴로, 한글은 설치된
  맑은 고딕 가운데 가장 가까운 굵기로 그리고(600은 Bold), 한글 사이 공백은 첫 글꼴의 폭을 씁니다. Cascadia Mono와 Bahnschrift의 줄 높이는 GDI
  값이 아니라 WPF처럼 글꼴의 typographic 값에서 구합니다(CI의 "Font metrics" 단계가 WPF 값을 출력합니다). CI 화면(100 %)에서 잰 글자 위치는
  WPF와 1픽셀 안에서 같습니다. 숫자 입력 칸의 크기는 WPF 스크린샷에서 잰 값입니다.
- **트레이 아이콘**: WPF처럼 작업 표시줄이 밝은지 어두운지에 따라 아이콘을 고르고(`tray-on-light.ico`/`tray-on-dark.ico`), 정상이 아니면
  상태 색 점을 찍습니다(`trayicon.rs`). 도구 설명·메뉴 항목·더블클릭·처음 숨길 때의 안내도 같습니다. 다른 점: 실행 중에 Windows 테마를 바꾸면
  바로 따라가고(WPF는 다시 켜야 할 수 있음), 우클릭 메뉴는 WinForms가 아니라 Windows 기본 메뉴 모양입니다.
- **실행 파일 정보**: `build.rs`가 IRON의 아이콘(`iron.ico`)과 제품·버전 정보를 `iron.exe`에 넣습니다. 작업 관리자에서 WPF 판과 구분되도록
  설명은 "IRON (Rust)"입니다. 디지털 서명은 없습니다.
- **마우스 동작**: 강조(hover), 손 모양 포인터, 도구 설명(tooltip), 추세 그래프를 끌어 시점 고르기는 IRON의 스타일과 문구를 옮겼습니다.
  도구 설명은 WPF 기본값처럼 1초 뒤에 포인터 아래에 뜨고, 100 ms 안에 옮겨 가면 바로 다음 것이 뜨며, 클릭·키·휠에 닫힙니다. 문구는
  뜨기 직전에만 만듭니다(`rust/iron/src/tips.rs`).
- **없는 동작**: 숫자 칸 사이 Tab 키 이동.
- **근사한 부분**: 숫자 입력 칸 글꼴은 14 DIP로 고정입니다. 전력 화면의
  요금 칸이 좁아 일부만 보일 때 WPF는 글자를 잘라 보여 주고, 이식본은 다 들어가는 항목만 그립니다. 패널 테두리의 그라데이션은 단색으로
  그립니다.
- **추세 분석**: IRON처럼 상단 줄의 "03 추세 분석" 버튼·`G`·램 칸 클릭으로 열고 `Esc`·`G`로 닫습니다. Ctrl+숫자는 IRON의 탭 순서
  (계측·프로세스·(전력·외부 장치)·설정)를 따르고, 추세 화면은 마지막 탭으로 저장하지 않습니다.

## 위험과 대응

- **PawnIO(6단계)**: 드라이버 호출과 레지스터 해석은 LHM·RAMSPDToolkit 소스(LHM 3d331e3, RAMSPDToolkit 3b47b96)를 따라
  옮겼지만 CI에는 Ryzen도 PawnIO도 없어 실제 값은 AM5 실기에서만 확인할 수 있습니다. 확인 항목: 관리자 실행 시 CPU 온도·전력이
  WPF IRON(IRON-DIMM.cmd)과 같은 범위인지, DIMM 4개 온도가 나오는지, 재부팅이 정상인지(사용자 보고: WPF IRON-DIMM 방식에서는
  재부팅 문제 없음, 2026-12-21). 옵션을 주지 않으면 PawnIO를 열지 않습니다.
- **FLUX PRO(7단계)**: 실제 장치 없이는 송신을 검증할 수 없습니다. 패킷 형식·하트비트·보류·재시도는 가짜 장치로 시험했고,
  실제 송신은 실기로 확인해야 합니다.
- **창 모드 조기 종료**: 4e707da의 CI 메모리 측정에서 창 모드가 두 번 모두 수 초 안에 종료(0xC000041D)됐고 트레이 모드는
  정상이었습니다. 원인은 아직 확인하지 못했습니다. `--exit-after N`(N초 뒤 정상 종료, 패닉·예외 위치를 stderr로 기록)을 넣고
  CI 스모크 단계에서 창·트레이·기본 설정 폴더 실행을 확인합니다. 82a9be7의 스모크에서 `--settings-dir`를 준 창 모드 3건은
  설정 저장까지 마쳤습니다(종료 코드는 해당 실행의 로그에서 확인 필요).
- **메모리 증가**: 기능을 더하면 26 MB보다 늘어납니다. 단계마다 측정하고, 큰 증가는 원인을 찾아 기록합니다.
- **화면 동등성**: IRON의 화면을 그대로 유지하는 것이 기준입니다. GDI와 WPF의 글자 그리기는 완전히 같을 수 없으므로 화면마다
  CI 스크린샷을 WPF 기준 화면과 비교하고, 남은 차이는 위 "화면에서 IRON과 다른 부분"에 적습니다.

## 확인 방법

- Linux: `cargo test --manifest-path rust/iron/Cargo.toml`, `cargo clippy --target x86_64-pc-windows-msvc`
- Windows CI: `.github/workflows/memory-baseline.yml`이 시험·빌드·스크린샷(실측·데모 전 탭·팝업·150 %·좁은 창)·스모크(창·트레이
  20–60초, 디버그·릴리스)·메모리 측정을 수행
- 사용자 PC: CI 산출물 `memory-baseline-kit`으로 GPU 메모리 포함 측정
