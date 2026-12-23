# 메모리 기준선 (memory baseline)

IRON을 Rust로 다시 만들 가치가 있는지 판단하려고, **같은 측정 방법으로** 여러 프로그램의 메모리를 비교합니다.
측정만 하며 IRON 코드는 바꾸지 않습니다.

## 후보

| 후보 | 무엇을 보려는가 |
|---|---|
| IRON compressed (창 / 트레이) | 기준선 측정 전까지 배포하던 압축 단일 파일 IRON |
| IRON plain (창 / 트레이) | 같은 빌드에서 단일 파일 압축만 끈 것 = 지금 `scripts/iron-publish.ps1`이 만드는 배포본 |
| 빈 WPF compressed / plain (창 / 트레이) | 창 1개 + 트레이 아이콘 + 1초 타이머뿐인 WPF 앱. .NET + WPF의 고정 비용 하한 |
| Rust Win32 (창 / 트레이) | 같은 일을 하는 Rust + Win32 API 앱. Rust로 갔을 때의 하한 |
| Rust egui/wgpu (창) | Rust GUI 툴킷(egui, GPU 렌더링)을 쓰면 하한이 얼마나 올라가는지 |
| IRON Rust (창 / 트레이) | `rust/iron`: 진행 중인 IRON Rust 이식본 (CPU·RAM·NVIDIA GPU·어댑터별 GPU 메모리 상위 프로세스) |

"IRON − 빈 WPF"는 IRON 자체 기능이 쓰는 몫이고, "빈 WPF − Rust"는 런타임·UI 프레임워크를 바꿔서 줄일 수 있는 최대치입니다.
Rust로 다시 만들어도 IRON 기능 몫(센서 라이브러리, 데이터, 그래프)은 상당 부분 남습니다.

## 측정 항목

- **Private MB**: 프로세스 전용 커밋 메모리 (작업 관리자의 "커밋 크기"). 시스템 RAM을 실제로 점유하는 쪽에 가장 가까운 값
- **Working set MB**: 지금 물리 메모리에 올라 있는 양 (공유 DLL 페이지 포함)
- **GPU dedicated / shared MB**: WDDM 카운터 `GPU Process Memory`. 로컬 AI 모델과 VRAM을 나눠 쓰는 몫. GPU가 없는 CI에서는 N/A
- **GPU local MB**: 같은 카운터의 `Local Usage`. IRON이 프로세스별로 표시하는 값입니다. Dedicated Usage는 다른 프로세스가 소유한 표면도 포함해 실제보다 크게 나올 수 있어 함께 기록합니다
- CPU %(기계 전체 기준), 핸들, 스레드, GDI/USER 개체

각 실행의 처음 60초(워밍업)는 제외하고 5초마다 표본을 잡아 중앙값을 냅니다. 후보는 라운드마다 번갈아 실행합니다.

## CI 결과의 한계

GitHub Windows 러너에는 GPU가 없어 WPF와 wgpu가 소프트웨어 렌더링(WARP)으로 돕니다. 따라서
- GPU 메모리 값이 나오지 않고,
- 렌더링 관련 메모리가 실제 GPU PC와 다를 수 있으며,
- egui/wgpu 후보는 GPU 어댑터를 못 찾고 바로 끝날 수 있습니다 (결과에 "exited early"로 표시).

**판단에 쓸 값은 실제 사용하시는 PC에서 잰 값입니다.** CI 결과는 상대 비교용 참고치입니다.

## 내 PC에서 측정하기

1. GitHub Actions의 `Memory baseline` 실행에서 `memory-baseline-kit` 아티팩트를 내려받아 압축을 풉니다.
2. 실행 중인 IRON이 있으면 종료합니다 (IRON은 한 번에 하나만 실행되므로 켜져 있으면 IRON 후보가 바로 끝납니다).
   로컬 AI 모델 등 무거운 작업은 측정 중에는 멈춰 두는 것이 비교에 좋습니다. HWiNFO는 평소처럼 켜 둬도 됩니다.
3. 압축을 푼 폴더에서 PowerShell을 열고 실행합니다 (총 약 후보 수 × 라운드 × 분; 기본값이면 약 1시간 30분).

```powershell
Get-ChildItem -Recurse | Unblock-File
powershell -ExecutionPolicy Bypass -File .\Measure-Memory.ps1 -Config .\candidates.json -Minutes 4 -Rounds 2 -Out .\results
```

4. `results\memory.json`과 `results\samples.csv`를 보내 주시면 해석하겠습니다. 파일에는 CPU·GPU 모델명, 논리 프로세서 수,
   RAM 용량, OS 버전만 들어가며 사용자·PC 이름은 들어가지 않습니다.

측정 중에는 후보 창이 차례로 떴다가 닫히고, 트레이 아이콘이 잠깐씩 생깁니다. 강제 종료하므로 트레이에 아이콘 흔적이
남을 수 있으나 마우스를 올리면 사라집니다.

## 직접 빌드하기 (Windows)

.NET 10 SDK와 Rust(MSVC 툴체인)가 필요합니다.

```powershell
./tools/memory-baseline/Build-Kit.ps1 -Kit memory-kit
```
