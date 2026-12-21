# IRON · Rust (이식 진행 중)

WPF IRON을 네이티브 Win32 Rust 프로그램으로 옮기는 중입니다. 계획과 단계별 상태는 `docs/IRON_RUST_PORT.md`에 있습니다.
WPF IRON을 아직 대체하지 않으며, 같은 세션에서 함께 실행할 수 있습니다.

## 지금 있는 것

- CPU 사용률(GetSystemTimes)과 커밋, RAM(GlobalMemoryStatusEx)
- NVIDIA GPU: 사용률·VRAM·온도·전력. NVML은 드라이버가 설치한 System32의 `nvml.dll`만 실행 시 불러옵니다.
- GPU 메모리 상위 프로세스 (IRON 규칙):
  - WDDM 카운터 `Local Usage`/`Non Local Usage`를 우선 쓰고, 없을 때만 `Dedicated Usage`/`Shared Usage`를 씁니다(두 종류를 섞지 않음).
  - 프로세스마다 전용 메모리가 가장 큰 어댑터의 값을 보여 주고, 다른 어댑터는 "+n"으로 표시합니다(합산하지 않음).
  - 어댑터 이름은 DXGI로 읽습니다. 읽지 못하면 LUID로 표시합니다.
  - 엔진 사용률은 엔진 그룹(3D·Compute·Copy·Video·기타)별 최대값 중 가장 큰 것을 표시합니다. 창을 연 직후 첫 갱신은 "—"입니다.
  - 읽지 못한 값은 0이 아니라 "—"로 표시합니다.
- 최근 60회 추세선, 알림 영역 아이콘(툴팁 요약, 왼쪽 클릭으로 창 열기·숨기기, 오른쪽 클릭 메뉴의 '완전 종료')
- 센서는 별도 스레드에서 읽습니다. 창이 보일 때 1초, 숨겨지면 5초 주기이며, 숨겨져 있을 때는 프로세스 카운터를 읽지 않습니다.
- 그리기는 GDI만 씁니다. 사용자 PC 측정에서 이 프로그램의 GPU 전용 메모리는 0 MB였습니다(이식 전 시제품 기준).

## 아직 없는 것

검색·정렬·필터·상세 패널, 프로세스 신원 판별, 설정 저장, 진단, 추세 분석 화면, 키보드 조작, HWiNFO REST,
PawnIO CPU·DIMM 온도, 저장장치 온도, 외부 장치(WireView, FLUX PRO).

## 실행

```powershell
.\iron.exe            # 창과 트레이 아이콘
.\iron.exe --tray     # 트레이로 시작
.\iron.exe --demo     # 모의 데이터 (제목에 '데모 데이터' 표시)
.\iron.exe --screenshot shot.bmp [--size 1100x760] [--dpi 96]   # 창 없이 한 장 그려 저장하고 종료
```

같은 세션에서 두 번째로 실행하면 새로 뜨지 않고 기존 창을 엽니다.

## 빌드·시험

Windows에서 Rust(MSVC 툴체인)로 빌드합니다. 규칙(카운터 이름 해석·집계·표시 형식) 시험은 어느 OS에서나 돕니다.

```powershell
cargo build --release --manifest-path rust/iron/Cargo.toml
cargo test --manifest-path rust/iron/Cargo.toml
```

CI의 `Memory baseline` 워크플로가 시험·빌드·스크린샷·메모리 측정을 함께 수행합니다.
