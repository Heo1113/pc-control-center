# IRON lite (Rust 시제품)

IRON의 핵심 화면만 Rust로 옮긴 시제품입니다. 메모리를 얼마나 줄일 수 있는지 확인하는 용도이며, IRON을 대체하지 않습니다.

## 포함한 것

- CPU 사용률(GetSystemTimes)과 커밋, RAM(GlobalMemoryStatusEx)
- NVIDIA GPU: 사용률·VRAM·온도·전력. NVML은 드라이버가 설치한 System32의 `nvml.dll`만 실행 시 불러옵니다.
- GPU 메모리 상위 프로세스: WDDM 카운터 `GPU Process Memory`의 전용·공유 할당을 어댑터별로 합산
- 최근 60회 추세선, 알림 영역 아이콘(툴팁에 요약, 왼쪽 클릭으로 창 열기·숨기기, 오른쪽 클릭 메뉴에서 '완전 종료')
- 창이 보일 때 1초, 숨겨지면 5초 주기. 숨겨져 있을 때는 프로세스 카운터를 읽지 않습니다.
- 그리기는 GDI만 씁니다. GPU 렌더링을 하지 않으므로 이 프로그램 자체는 VRAM을 쓰지 않는 것을 목표로 합니다(실기 측정 전).

## 아직 없는 것 (IRON에만 있음)

HWiNFO REST, PawnIO CPU·DIMM 온도, 저장장치 온도, 외부 장치(FLUX PRO 등), 프로세스 신원 판별, 검색·정렬·필터,
상세 패널, 설정 저장, 진단, 추세 분석 화면, 키보드 조작.

## 실행

```powershell
.\iron-lite.exe            # 창과 트레이 아이콘
.\iron-lite.exe --tray     # 트레이로 시작
.\iron-lite.exe --demo     # 모의 데이터 (제목에 '데모 데이터' 표시)
.\iron-lite.exe --screenshot shot.bmp [--size 1100x760] [--dpi 96]   # 창 없이 한 장 그려 저장하고 종료
```

같은 세션에서 두 번째로 실행하면 새로 뜨지 않고 기존 창을 엽니다. IRON과는 함께 실행할 수 있습니다.

## 빌드·시험

Windows에서 Rust(MSVC 툴체인)로 빌드합니다. 모델(집계·표시 형식·툴팁) 시험은 어느 OS에서나 돕니다.

```powershell
cargo build --release --manifest-path rust/iron-lite/Cargo.toml
cargo test --manifest-path rust/iron-lite/Cargo.toml
```

CI의 `Memory baseline` 워크플로가 빌드·시험·스크린샷·메모리 측정을 함께 수행합니다.
