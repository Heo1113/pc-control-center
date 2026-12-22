# IRON · Rust (이식 진행 중)

WPF IRON을 네이티브 Win32 Rust 프로그램으로 옮기는 중입니다. 계획, 단계별 상태, IRON과 다르게 동작하는 부분은
`docs/IRON_RUST_PORT.md`에 있습니다. WPF IRON을 아직 대체하지 않으며, 같은 세션에서 함께 실행할 수 있습니다
(단일 인스턴스 이름 `Local\IronRust.SingleInstance`, 창 제목은 WPF IRON과 같게 "IRON   /   화면 이름").

## 들어 있는 것

- **탭**: 계측(개요), 프로세스, 추세 분석(`G`), 전력 · WireView, 외부 장치, 설정(진단·데이터 출처 포함)과 트레이 팝업(`T`).
- **CPU·RAM**: 사용률(GetSystemTimes), 커밋, RAM, CPU 이름(레지스트리). Tctl·패키지 전력·DIMM 온도는 PawnIO로 읽습니다
  (`IRON-DIMM.cmd`, 관리자 권한). HWiNFO는 쓰지 않습니다.
- **NVIDIA GPU**: 사용률·VRAM·온도·전력·전력 한도·클럭. NVML은 System32의 `nvml.dll`만 실행 시 불러옵니다.
- **프로세스 GPU 메모리(IRON 규칙)**: WDDM `Local`/`Non Local` 우선(없으면 `Dedicated`/`Shared`, 섞지 않음), 어댑터별 분리,
  목록 기준, 엔진 사용률, DXGI 어댑터 이름. 검색·정렬·GPU 필터·상세 패널·키보드 탐색.
- **프로세스 신원**: 서비스 호스트(svchost)·COM 서러게이트(dllhost)·WebView2·스크립트 실행기(cmd, PowerShell, Python, Node,
  Java, dotnet, WSL) 판별, 버전 정보·서비스 관리자·레지스트리 근거, "~"(추정) 표시, 명령줄 민감정보 마스킹, 역할 사전,
  프로그램 아이콘(없으면 첫 글자).
- **저장장치**: NVMe 온도(Windows 드라이버), 디스크 읽기 속도.
- **Windows 종료·재시작**: 종료 신호를 받으면 센서 읽기(PawnIO 포함)와 FLUX 송신을 먼저 멈춥니다.
- **외부 장치**: Antec FLUX PRO 온도 송신(설정에서 켤 때만, iUnity 실행 중 보류), FLUX·WireView USB 연결 감지.
- **설정**: WPF IRON과 같은 `settings.json` 스키마(`%LOCALAPPDATA%\IRON-Rust`, 처음 실행 때 IRON 설정 가져오기), 경보,
  창 배치(기본·반폭·최대, Ctrl+0), 닫기 동작.
- 센서는 별도 스레드에서 읽습니다. 창이 보이면 1초, 숨기면 5초 주기이고, 숨겨져 있을 때는 프로세스 카운터를 읽지 않습니다.
  그리기는 GDI만 씁니다.

## 아직 없는 것

WireView Pro II의 실측값(HWiNFO를 빼면서 읽는 경로가 없어졌습니다. 전력 화면은 모의 데이터에서만 채워집니다).

## 배포본 만들기

```powershell
./scripts/iron-rust-publish.ps1 -OutputDir dist   # dist/IRON-Rust-win-x64(.zip): iron.exe, SHA-256, BUILD-INFO.txt
```

## 실행

```powershell
.\iron.exe                         # 창과 트레이 아이콘
.\iron.exe --tray                  # 트레이로 시작 (--minimized 같음)
.\iron.exe --demo                  # 모의 데이터 (--source mock 같음)
.\iron.exe --tab processes --layout half --settings-dir D:\iron-settings --external-devices on
.\IRON-AutoStart.cmd                # 관리자 권한: 부팅(로그인)할 때 켜기 / 끄기
.\IRON-DIMM.cmd                    # 관리자 권한: CPU·램 온도(PawnIO)까지
.\iron.exe --screenshot shot.bmp [--tab T | --popup] [--size 1100x820] [--dpi 96]   # 창 없이 한 장 그려 저장
.\iron.exe --exit-after 20         # 스모크 시험: 20초 뒤 정상 종료, 패닉·예외 위치를 stderr로 기록
```

같은 세션에서 두 번째로 실행하면 새로 뜨지 않고 기존 창을 엽니다.

## 빌드·시험

Windows에서 Rust(MSVC 툴체인)로 빌드합니다. 규칙(카운터 해석·집계·프로세스 신원·FLUX 패킷) 시험은 어느 OS에서나 돕니다.

```powershell
cargo build --release --manifest-path rust/iron/Cargo.toml
cargo test --manifest-path rust/iron/Cargo.toml
```

CI의 `Memory baseline` 워크플로가 시험·빌드·스크린샷·스모크·메모리 측정을 함께 수행합니다.
