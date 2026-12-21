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
- 같은 세션에서 WPF IRON과 함께 실행할 수 있게 단일 인스턴스 이름(`Local\IronRust.SingleInstance`)과 창 제목
  ("IRON · Rust")을 분리했습니다. 전환 시점에 정합니다.

## 단계

상태는 2026-12-21 기준입니다. "코드 완료"는 Linux 시험과 Windows 대상 clippy를 통과했다는 뜻이며, 실기(GPU·HWiNFO·장치가 있는
사용자 PC) 확인과는 다릅니다.

| 단계 | 내용 | 상태 |
|---|---|---|
| 0 | 메모리 기준선, 압축 끈 배포, Rust 시제품 | 완료 |
| 1 | WDDM 프로세스 GPU 메모리(IRON 규칙: Local/Non Local 우선, 어댑터별 분리, 목록 기준, 엔진 사용률, DXGI 이름, 수집 스레드) | 코드 완료, Windows CI 스크린샷 확인. GPU 실기 확인 전 |
| 2 | 프로세스 화면(검색 `/`·Ctrl+F, 머리글 정렬, 키보드 탐색, GPU 필터 `[` `]` `0`, 상세 패널), 프로세스 신원(서비스 호스트·COM 서러게이트·실행기 판별, 명령줄 마스킹, 역할 사전), PID 재사용 구분 | 코드 완료(신원 규칙은 IRON 시험을 그대로 옮겨 통과, 프로그램 아이콘·글자 표시 포함) |
| 3 | 개요·전력·추세(GPU 클럭·전력 한도, CPU 이름, NVMe 온도·디스크 읽기, 60초 추세 `G`, 경보·상태 규칙, 진단·데이터 출처) | 코드 완료, Windows CI 스크린샷 확인 |
| 4 | 설정과 창(`settings.json` 같은 스키마, `--settings-dir`, 창 배치 순환·Ctrl+0, 닫기 동작, 트레이 팝업 `T`, CLI 옵션) | 코드 완료 |
| 5 | HWiNFO REST(RC3 규칙: CPU Tctl·패키지 전력, NVMe, WireView 핀 전류 연속 측정, 측정 시계·신선도, 루프백만) | 코드 완료, 모의 서버 통합 시험 통과. 실제 HWiNFO 확인 전 |
| 6 | PawnIO(Ryzen Tctl·패키지 전력, DIMM 온도) | 미이식 (아래 "이식하지 않은 것") |
| 7 | Antec FLUX PRO HID 출력(iUnity 보류, 7초 신선도, 15초 재시도, 1초 하트비트), USB 연결 감지(FLUX·WireView) | 코드 완료, 가짜 장치 시험 통과. 실제 장치 확인 전 |
| 8 | 배포·전환(배포 스크립트 `scripts/iron-rust-publish.ps1`: 처음부터 빌드, 경로 제거, BUILD-INFO·SHA-256, 결정적 zip, CI에서 두 번 빌드해 일치 확인 / 동등성 점검표 / WPF 퇴역 여부는 사용자 결정) | 배포 스크립트 작성, 나머지 예정 |

## IRON과 다르게 동작하는 부분

- **FLUX PRO 송신 조건**: IRON은 PawnIO CPU 값이 있을 때만 송신을 켭니다. 이 이식본에는 PawnIO가 없으므로, 신선한(7초 이내)
  HWiNFO CPU Tctl이 있으면 송신합니다. 모의 데이터일 때는 송신하지 않습니다.
- **프로세스 신원 조회 범위**: IRON은 시스템의 모든 프로세스를 식별합니다. 이 이식본은 메모리를 아끼려고 표에 나오는 프로세스
  (GPU 메모리를 쓰는 프로세스)만 식별합니다. 식별 전에는 실행 파일 이름과 "식별 중"을 보여 줍니다.
- **프로세스 아이콘·패키지 ID**: 아이콘은 실행 파일의 첫 아이콘(ExtractIconEx)만 읽고, 없으면 IRON처럼 실행 파일 이름의 첫
  글자를 보여 줍니다(IRON은 셸 아이콘으로 한 번 더 찾습니다). 아이콘 핸들은 최대 256개까지 실행 중 유지합니다. 패키지 이름·AUMID는
  표시 문구에 쓰이지 않아 읽지 않습니다.
- **검색**: IRON과 같게 실행 파일 이름·PID·식별 이름만 찾습니다. 이식 초기에 명령줄도 찾게 했던 것을 IRON 규칙으로 되돌렸습니다.

## 이식하지 않은 것

- **PawnIO(6단계)**: IRON은 LibreHardwareMonitorLib을 통해 PawnIO 드라이버와 서명된 모듈 바이너리(CPU SMN·MSR, SMBus)를
  씁니다. Rust로 옮기려면 그 모듈 바이너리를 저장소나 실행 파일에 넣어야 하고, 관리자 권한과 AM5 실기 검증이 필요합니다.
  서드파티 바이너리 포함(라이선스)과 재부팅 문제 보고가 있었던 영역이라는 점 때문에 사용자 결정 전에는 진행하지 않습니다.
  그동안 CPU Tctl·패키지 전력은 HWiNFO 값을 씁니다.

## 위험과 대응

- **PawnIO/LibreHardwareMonitorLib(6단계, 미이식)**: Rust에 대응 라이브러리가 없습니다. PawnIO 드라이버의 공개 인터페이스로
  CPU(SMN·MSR)와 SMBus(SPD5118)를 직접 읽어야 하며, AM5 실기에서만 검증할 수 있습니다. 실기 검증이 어려우면
  HWiNFO 값으로 대신하는 방안을 함께 검토합니다. 재부팅 문제 보고가 있었던 영역이므로 실기 확인 전에는 기본으로 켜지 않습니다.
- **FLUX PRO(7단계)**: 실제 장치 없이는 송신을 검증할 수 없습니다. 패킷 형식·하트비트·보류·재시도는 가짜 장치로 시험했고,
  실제 송신은 실기로 확인해야 합니다.
- **창 모드 조기 종료**: 4e707da의 CI 메모리 측정에서 창 모드가 두 번 모두 수 초 안에 종료(0xC000041D)됐고 트레이 모드는
  정상이었습니다. 원인은 아직 확인하지 못했습니다. `--exit-after N`(N초 뒤 정상 종료, 패닉·예외 위치를 stderr로 기록)을 넣고
  CI 스모크 단계에서 창·트레이·기본 설정 폴더 실행을 확인합니다. 82a9be7의 스모크에서 `--settings-dir`를 준 창 모드 3건은
  설정 저장까지 마쳤습니다(종료 코드는 해당 실행의 로그에서 확인 필요).
- **메모리 증가**: 기능을 더하면 26 MB보다 늘어납니다. 단계마다 측정하고, 큰 증가는 원인을 찾아 기록합니다.
- **화면 동등성**: WPF의 레이아웃·글꼴을 GDI로 똑같이 만들 수는 없습니다. 정보와 동작의 동등성을 기준으로 하고,
  화면 차이는 스크린샷으로 비교해 사용자가 판단합니다.

## 확인 방법

- Linux: `cargo test --manifest-path rust/iron/Cargo.toml`, `cargo clippy --target x86_64-pc-windows-msvc`
- Windows CI: `.github/workflows/memory-baseline.yml`이 시험·빌드·스크린샷(실측·데모 전 탭·팝업·150 %·좁은 창)·스모크(창·트레이
  20–60초, 디버그·릴리스)·메모리 측정을 수행
- 사용자 PC: CI 산출물 `memory-baseline-kit`으로 GPU 메모리 포함 측정
