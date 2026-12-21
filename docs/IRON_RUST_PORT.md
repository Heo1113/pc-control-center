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

| 단계 | 내용 | 상태 |
|---|---|---|
| 0 | 메모리 기준선, 압축 끈 배포, Rust 시제품(CPU·RAM·NVML·프로세스 GPU 메모리) | 완료 |
| 1 | WDDM 프로세스 GPU 메모리를 IRON 규칙으로: Local/Non Local 우선(없으면 Dedicated/Shared, 섞지 않음), Total Committed, 어댑터(LUID)별 분리와 대표 어댑터 선택, 목록 기준(전용 1 MiB·공유/커밋 16 MiB), 엔진 사용률(그룹별 최대, 기준 수집 후 표시), DXGI 어댑터 이름, 수집 전용 스레드 | 진행 중 (코드·Linux 시험 완료, Windows CI·실기 확인 전) |
| 2 | 프로세스 화면: 검색(`/`, Ctrl+F), 머리글 정렬, 키보드 탐색(↑↓ Home End Enter Esc), GPU 필터(`[` `]` `0`), 상세 패널(어댑터별 전용·공유 비교), 프로세스 신원(서비스 호스트 판별, 명령줄 마스킹, 역할 사전, 아이콘), PID 재사용 구분(생성 시각) | 예정 |
| 3 | 개요·전력·추세: GPU 카드(클럭·전력 한도), CPU 이름, 저장장치 온도·디스크 읽기, 공통 시간축 60초 추세(`G`), 경보·상태 규칙(Alerts, StatusRules), 진단 화면 | 예정 |
| 4 | 설정과 창: `settings.json` 호환(같은 폴더·같은 스키마 읽기/원자적 쓰기), `--settings-dir`, 창 위치·크기 기억, 기본→반폭→최대 순환과 Ctrl+0, 닫기 동작(트레이/종료), 트레이 팝업(`T`, 상위 프로세스 선택 시 이동), CLI 옵션 호환(`--source mock`, `--tab`, `--layout`, `--external-devices`, `--tray`, `--minimized`) | 예정 |
| 5 | HWiNFO REST: CPU 패키지 전력, WireView Pro II(핀 전류 연속 측정 경고 IRON-02, 커넥터 온도), 측정 시계·신선도 | 예정 |
| 6 | PawnIO: Ryzen Tctl/Tdie·패키지 전력, DIMM 온도(`--cpu-pawnio`, `--ram-pawnio N`). LibreHardwareMonitorLib을 대신할 Rust 구현이 필요 | 예정, 위험 큼 |
| 7 | Antec FLUX PRO HID 출력: iUnity 감지 시 보류, 7초 넘은 값 보류, USB 실패 시 15초 뒤 재확인, 종료 시 연결 해제 | 예정 |
| 8 | 배포·전환: 배포 스크립트, BUILD-INFO·SHA-256, 동등성 점검표 통과 후 WPF 퇴역 여부를 사용자가 결정 | 예정 |

## 위험과 대응

- **PawnIO/LibreHardwareMonitorLib(6단계)**: Rust에 대응 라이브러리가 없습니다. PawnIO 드라이버의 공개 인터페이스로
  CPU(SMN·MSR)와 SMBus(SPD5118)를 직접 읽어야 하며, AM5 실기에서만 검증할 수 있습니다. 실기 검증이 어려우면
  HWiNFO 값으로 대신하는 방안을 함께 검토합니다. 재부팅 문제 보고가 있었던 영역이므로 실기 확인 전에는 기본으로 켜지 않습니다.
- **FLUX PRO(7단계)**: 실제 장치 없이는 송신을 검증할 수 없습니다. 패킷 형식은 단위 시험으로, 송신은 실기로 확인합니다.
- **메모리 증가**: 기능을 더하면 26 MB보다 늘어납니다. 단계마다 측정하고, 큰 증가는 원인을 찾아 기록합니다.
- **화면 동등성**: WPF의 레이아웃·글꼴을 GDI로 똑같이 만들 수는 없습니다. 정보와 동작의 동등성을 기준으로 하고,
  화면 차이는 스크린샷으로 비교해 사용자가 판단합니다.

## 확인 방법

- Linux: `cargo test --manifest-path rust/iron/Cargo.toml`, `cargo clippy --target x86_64-pc-windows-msvc`
- Windows CI: `.github/workflows/memory-baseline.yml`이 시험·빌드·스크린샷(실측·데모·150 %·좁은 창)·메모리 측정을 수행
- 사용자 PC: CI 산출물 `memory-baseline-kit`으로 GPU 메모리 포함 측정
