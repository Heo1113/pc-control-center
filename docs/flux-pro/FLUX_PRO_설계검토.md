# Antec FLUX PRO 케이스 온도 표시 — iUnity 대체 설계 검토

2026-12-08 · 기준점 run 22(`2c1b5ae`, `fix/iron-stage2-reaudit`) · **코드 변경·HID 송신 없음(설계만)**

## 0. 결론 요약

- **패킷:** 기존 `FluxPacket`(12바이트)의 헤더, 자릿수, 체크섬은 공개 구현 5개와 같습니다. 다만 아래 세 가지는 고쳐야 합니다.
  - 값 없음 처리: 지금은 `00.0`을 보내서 실제 0 °C로 오인될 수 있습니다.
  - 근거 표기: 주석이 존재하지 않는 문서(`docs/06 §1.2`)를 출처로 적고 있습니다.
  - Report ID: Windows 전송 계층에서 앞에 붙여야 합니다.
- **근거 수준:** 공식 사양이나 iUnity 소스는 공개되어 있지 않습니다. 근거는 커뮤니티 역공학 구현뿐입니다(독립 계열 3개). 그래서 **실기 판독 시험(V1) 전에는 송신을 기본값으로 켜지 않아야 합니다.**
- **CPU 온도:** HWiNFO 없이 Ryzen Tctl을 안전하게 읽는 방법은 이 PC 조건(일반 사용자 권한, 새 커널 드라이버 없음)에서는 없습니다.
  - 1단계는 이미 검증된 HWiNFO REST의 Tctl과 NVML GPU 온도를 씁니다.
  - 송신 계층은 온도 공급 인터페이스로 분리합니다.
- **표시 대상 선택:** 기존 CPU 선택지 3개 중 `CPU Package`와 `Core Max`는 실측 모드에서 항상 N/A입니다(`Composer.cs:39`가 null을 넣음). 기존 결함입니다.

## 1. 실제 프로토콜 근거

### 1.1 조사한 공개 구현 (소스 직접 열람)

| 저장소 | 언어·전송 | 패킷 | Report ID | 주기 | 값 없음 | 종료 처리 | iUnity | 라이선스 |
|---|---|---|---|---|---|---|---|---|
| nishtahir/antec-flux-pro-display | Rust, rusb `write_bulk`(Interrupt OUT 엔드포인트, 기본 0x03), 인터페이스 0 | `55 AA 01 01 06` + CPU 3자리 + GPU 3자리 + 합계 체크섬 | 없음(libusb) | 1000 ms | `EE EE EE` | 정상 종료 시 0,0 송신 | 언급 없음 | GPL-3.0 |
| Reikooters/antec-flux-pro-display (nishtahir 파생) | Rust, `write_interrupt` | 같음 | 없음 | 1000 ms | `EE EE EE` | 없음 | 언급 없음 | GPL-3.0 |
| AKoskovich/antec_flux_pro_display_service (보관됨) | Python, pyusb | 같음(체크섬 +7은 헤더 합 263의 하위 바이트) | 없음 | 500 ms | 0 | 없음 | 언급 없음 | 표시 없음 |
| shroudedhorizon/antec-flux-pro-display-lightweight | C#, HidLibrary `Write` | 같음 | **`0x00` 선행, 길이는 `OutputReportByteLength`로 패딩** | 1300 ms | 0 | 핸들만 해제 | **`iunity`, `AntecHardwareMonitorWindowsService` 프로세스가 있으면 실행 거부**(종료시키지 않음) | GPL-3.0 |
| motiop/antec-flux-pro-display-windows (IRON 문서가 인용한 출처) | PowerShell, HidSharp `Write` | 같음 | **`0x00` 선행, 13바이트** | 1 s | `EE EE EE` | 핸들 해제 | 언급 없음 | MIT |

참고 사항:
- techtronika 주소는 shroudedhorizon 저장소 내용을 반환했습니다. 같은 저장소인지는 확인하지 못했습니다.
- 라이선스 때문에 GPL 코드는 복사하지 않습니다. 사실(바이트 배치)만 참고하고, 구현은 새로 작성합니다.

### 1.2 확인된 사실과 미확인 사항

| 항목 | 상태 |
|---|---|
| VID 0x2022 / PID 0x0522 | 5개 모두 같음. IRON `UsbPresence.FluxPro`와 같음 |
| 12바이트 배치, 자릿수(십·일·소수 첫째), 체크섬(바이트 0~10 합의 하위 8비트) | 5개 모두 같음. IRON `FluxPacket`과 같음 |
| Windows 쓰기 방식 | HID 출력 보고서(WriteFile 계열). Report ID `0x00`을 앞에 붙임(C#·PowerShell 구현) |
| 출력 보고서 길이 | **미확인.** 한 구현은 `OutputReportByteLength`로 패딩, 다른 구현은 13바이트. 실기에서 `HidP_GetCaps`로 확인 필요(V0) |
| 헤더 `01 01 06`의 의미 | **미확인**(모든 구현이 상수로만 씀) |
| `EE EE EE`가 화면에 어떻게 보이는지 | **미확인**(구현 주석 없음). V1에서 확인 |
| 송신이 끊기면 화면이 어떻게 되는지(마지막 값 유지·공백·자체 모드) | **어느 구현에도 없음.** 안전상 가장 중요한 미확인 항목. V1에서 확인 |
| 100 °C 이상 | 두 자리 형식이라 표현 불가. IRON은 99.9로 고정(motiop와 같음) → 표시 옆 경고로 보완 필요 |
| iUnity 공식 프로토콜 | **확인 불가**(공개 자료 없음). 공식 송신을 직접 보려면 USB 캡처(USBPcap 드라이버 설치)가 필요한데, PC 설정 변경이라 기본 계획에서는 제외하고 선택 항목으로 둠 |

### 1.3 기존 `FluxPacket` 정확성 판정

- **같은 점:** 헤더, 자릿수 배치, 체크섬, 0~99.9 고정.
- **다른 점 1 — 반올림:** IRON은 소수 첫째 자리에서 반올림합니다(`AwayFromZero`). 다른 구현은 대부분 절사합니다. 표시 오차 0.1 °C 이내라 유지해도 됩니다.
- **다른 점 2 — 값 없음:** IRON은 `00.0`을 보냅니다. 0 °C가 실제 값처럼 보이므로 **결함**입니다.
  - 제안: 값 없음은 `EE EE EE`(Rust·PowerShell 구현과 같음)로 바꿉니다. 단, 이 표시가 화면에서 어떻게 보이는지는 V1 판독 전까지 미확정입니다.
- **다른 점 3 — Report ID:** 12바이트는 페이로드이고, Windows 전송 계층이 `0x00` Report ID와 보고서 길이 패딩을 붙여야 합니다. `FluxPacket` 자체는 바꾸지 않습니다.
- **근거 주석:** 주석을 위 공개 구현과 미확인 사항으로 고칩니다.

## 2. 재사용할 기존 구현

| 기존 코드 | 재사용 방식 | 필요한 수정 |
|---|---|---|
| `Iron.Stage2/Windows/UsbPresence.cs` (`VID_2022&PID_0522`, SetupAPI 읽기 전용, 10초 간격) | 장치 존재 판단 그대로 | 장치 변경 알림 시 즉시 재확인 |
| `MainWindow.WndProc` 장치 변경·절전 복귀 훅(run 20에서 추가) | 송신기에 같은 신호 전달 | 절전 진입(`PBT_APMSUSPEND` 0x4) 추가: 진입 시 핸들 닫기 |
| `FluxPacket` | 페이로드 생성 | 값 없음 → `EE`, 근거 주석. 송신기가 쓰도록 `Iron.Stage2`로 이동(App은 참조) |
| `FluxViewModel` (상태 5종, CPU·GPU 대상 선택, 패킷 미리보기, 트레이 경고) | 화면·상태 표시 그대로 | `Disabled`(기본) 상태 추가, 실측 모드 "(모의)" 문구 제거 |
| `FluxViewModel.TargetTemperature` (5080 / 5060 Ti / 자동 더 뜨거운 쪽) | GPU 선택 그대로 | 없음 |
| CPU 센서 선택 (`Ryzen Tctl/Tdie`, `CPU Package`, `Core Max`) | Tctl만 유효 | 실측 모드에서 공급되지 않는 항목은 선택지에서 빼거나 "공급 없음"으로 표시(기존 결함) |
| NVML GPU 온도 (`HardwareMonitor` 공유 판독기) + 신선도(`FreshValues`) | GPU 온도와 신선도 그대로 | 없음 |
| HWiNFO REST Tctl (run 20~22 실측 검증) + 측정 시계·정지 판정 | CPU 온도와 신선도 그대로 | 없음 |
| Stage 2 프로세스 수집(2초 간격 스냅샷) | iUnity 프로세스 감지에 재사용(추가 열거 없음) | 이름 목록 추가 |
| `DiskInventoryReader`의 P/Invoke 방식(새 NuGet 없음, 접근 권한 0) | HID 열거·속성 조회도 같은 방식 | 새 파일 |
| `Compare-WindowPerf.ps1`(교차 A/B 측정), `RealProbe` CPU % | 성능 비교 그대로 | 송신 켬/끔 인자 추가 |

## 3. HID 송신 설계 (승인 전 미구현)

### 3.1 장치 식별

1. SetupAPI로 HID 인터페이스(`GUID_DEVINTERFACE_HID`)를 열거합니다.
2. 각 인터페이스를 **접근 권한 0**으로 열어 `HidD_GetAttributes`로 VID/PID가 0x2022/0x0522인지 봅니다.
3. 맞는 인터페이스는 `HidP_GetCaps`로 `OutputReportByteLength ≥ 13`인지 확인합니다.
4. 조건을 만족하는 인터페이스가 **정확히 하나**일 때만 송신 대상으로 삼습니다.
   - 0개면 "미연결"입니다.
   - 2개 이상이면 "장치 모호 — 송신 안 함"입니다.
5. 다른 HID 장치나 COM 포트(WireView VCP `VID_0483&PID_5740`)는 열지 않습니다.

### 3.2 전송

- 쓰기 핸들은 `GENERIC_WRITE`, 공유 읽기·쓰기, overlapped로 엽니다.
- 버퍼는 `[0x00] + 12바이트 + 0 패딩`으로, 길이는 `OutputReportByteLength`입니다.
- `WriteFile`은 1초 제한입니다. 넘기면 `CancelIoEx`로 취소하고 실패로 처리합니다.
- 한 번에 쓰기 하나만 진행합니다(대기열 없음). 이전 쓰기가 안 끝났으면 이번 주기는 건너뜁니다.
- 주기는 1초입니다(공개 구현 0.5~1.3 s 범위). 전용 저우선 스레드 하나를 씁니다.
- 새 NuGet 없이 `hid.dll`·`setupapi.dll`·`kernel32.dll`을 P/Invoke합니다.

### 3.3 활성화 정책

- 설정 `flux.sendEnabled`의 기본값은 `false`입니다.
- 사용자가 설정에서 명시적으로 켜야 합니다. 켤 때 "iUnity와 동시에 쓰지 않음" 확인 문구를 띄웁니다.
- 실측 모드에서만 동작합니다. 모의 모드에서는 열지 않습니다.
- 켜져 있어도 V1 판독 시험이 끝나기 전에는 배포 키트에서 기본으로 켜지지 않습니다.

### 3.4 상태 머신

`Disabled → Waiting(장치 없음) → Conflict(iUnity) → Sending ⇄ Holding(값 없음·정지) → Error(재시도 대기)`

| 상황 | 처리 |
|---|---|
| CPU 또는 GPU 값 없음·신선도 초과(HWiNFO 정지 포함) | 해당 칸만 `EE`(V1에서 표시 확인 후). 확인 전이거나 둘 다 5초 이상 없으면 송신을 멈추는 쪽을 선택(마지막 값 고정 위험은 V1 결과로 결정) |
| USB 분리 (`WriteFile` 실패, `ERROR_DEVICE_NOT_CONNECTED` 등) | 핸들 닫음 → `Waiting`. 장치 변경 알림 또는 10초 존재 확인 뒤 다시 식별(3.1) |
| 연속 쓰기 실패 | 1·2·4·8초(최대 30초) 간격으로 재시도. 핸들 누적 없음(실패 즉시 닫음) |
| 절전 진입 | 송신 중지, 핸들 닫음 |
| 절전 복귀 | 2초 뒤 다시 식별. 그 전에는 보내지 않음 |
| 종료(Dispose) | 송신 중지. 3초 제한 안에서 마지막 패킷 정책을 적용(V1 결과에 따라 `EE EE` 한 번 또는 아무것도 보내지 않음). 진행 중인 쓰기는 취소 후 핸들 닫음. 기존 종료 제한 시간 구조를 그대로 따름 |
| 100 °C 이상 | 99.9로 고정, IRON 화면에 "디스플레이 상한 초과" 표시 |

## 4. iUnity 충돌 방지

- **감지 대상(후보, 실기 확인 필요):**
  - 프로세스 `iunity`, `AntecHardwareMonitorWindowsService`(shroudedhorizon 구현 근거)
  - 같은 이름의 Windows 서비스(`ServiceController`, 상태 조회 권한만 사용)
  - 기존 `gates.json`의 `iUnity`
  - V0에서 실제 이름, 실행 파일 경로, 시작 유형을 읽기 전용으로 확인한 뒤 목록을 확정합니다.
- **감지 방식:** Stage 2의 2초 프로세스 스냅샷을 재사용합니다. 서비스 상태는 10초마다 조회합니다.
- **충돌 처리:**
  - 하나라도 실행 중이면 `Conflict` 상태로 바꾸고, 열린 핸들을 즉시 닫습니다. 열기도 하지 않습니다.
  - 화면에 "iUnity 실행 중 — 표시 송신 보류(iUnity를 종료하지 않음)"를 표시합니다.
  - iUnity가 끝나면 다음 주기부터 다시 식별합니다.
- **하지 않는 일:** 프로세스 종료, 서비스 중지, 시작 유형 변경, 레지스트리 변경. HID는 여러 프로그램이 동시에 쓸 수 있어 열기 실패로는 충돌을 알 수 없으므로, 반드시 프로세스와 서비스로 판단합니다.
- **남는 위험:** IRON이 보내는 도중 iUnity가 시작되면, 감지까지 최대 2초간 두 프로그램의 값이 번갈아 표시될 수 있습니다.
- **서비스 상주 시:** iUnity 서비스가 자동 시작으로 상주하는 구성이면, 사용자가 직접 끄기 전까지 IRON은 송신하지 않습니다. 이것은 의도된 동작입니다.

## 5. 온도 공급 경로

- **GPU:** 기존 NVML(공유 `HardwareMonitor`)과 신선도 판정을 그대로 씁니다.
- **CPU(HWiNFO 없이) 조사 결과:**

  | 방법 | 판단 |
  |---|---|
  | LibreHardwareMonitorLib + PawnIO | 관리자 권한과 커널 드라이버 설치(PC 변경)가 필요합니다. 이 저장소는 이미 같은 이유로 "평가 후 미채택"했습니다(`modules/local-ai-performance-center/THIRD-PARTY-NOTICES.md`). 또 Controller 그룹(Heatmaster 직렬 포트 탐색, 일부 USB 컨트롤러의 HID 열기)이 WireView COM 포트에 닿을 수 있다고 추정합니다(이번에 LHM 소스는 확인하지 않음). 쓰게 되면 Controller·PSU 그룹을 끄고 소스로 확인해야 합니다 |
  | WinRing0 | 취약 드라이버로 차단 대상. 제외 |
  | WMI `MSAcpi_ThermalZoneTemperature` | 관리자 권한 필요, CPU Tctl이 아닌 ACPI 영역 값. 제외 |
  | AMD Ryzen Master SDK | Ryzen Master 드라이버 설치와 관리자 권한 필요, 배포 조건 제약. 제외 |
  | **HWiNFO REST Tctl(현행)** | run 20~22에서 실측 오차 0 °C 검증. **1단계 채택** |

- **분리 구조:** 송신기는 `IFluxTemperatureSource`(CPU·GPU 값과 신선도)만 봅니다. HWiNFO가 없으면 CPU 칸만 값 없음이 되고, GPU는 계속 보냅니다. CPU 공급자를 바꿔도 송신 계층은 바뀌지 않습니다.
- **WireView2 영향:**
  - 송신기는 3.1의 HID 인터페이스 하나만 열고, COM 포트는 열거하지도 열지도 않습니다.
  - 새 CPU 공급자는 추가하지 않습니다(1단계).
  - 실기(V5)에서 WireView2 PID와 시작 시각이 유지되고 값이 계속 갱신되는지 확인합니다.

## 6. 예상 변경 파일 (승인 후)

**신규**
- `src/Iron.Stage2/Flux/FluxSender.cs` — 상태 머신, 전용 스레드, 종료 처리
- `src/Iron.Stage2/Flux/IFluxTemperatureSource.cs` — HWiNFO Tctl + NVML 구현 포함
- `src/Iron.Stage2/Flux/IUnityDetector.cs`
- `src/Iron.Stage2/Windows/FluxHidDevice.cs` — 열거·식별·쓰기 P/Invoke, 가짜 전송 인터페이스
- `tests/Iron.Stage2.Tests/FluxSenderTests.cs`, `FluxPacketTests.cs` — 가짜 전송으로 상태 머신, 분리·재연결, 절전, 종료, 충돌, 값 없음 검증
- `docs/IRON_FLUX_PRO.md`

**수정**
- `src/Iron.App/Presentation/Rules.cs` — `FluxPacket` 이동(App은 참조)
- `src/Iron.App/Presentation/DeviceViewModels.cs` — `Disabled` 상태, 실측 CPU 선택지
- `src/Iron.App/Presentation/TelemetrySource.cs` — `FluxReading` 실제 상태
- `src/Iron.Stage2/Stage2Collector.cs`, `Stage2Frame.cs` — 송신기 호스팅, 상태 노출
- `src/Iron.App/MainWindow.xaml.cs`, `Hosting/Native.cs`, `App.xaml.cs` — 절전 진입·복귀, 장치 변경 전달
- `src/Iron.App/Views/SettingsView.xaml` — 기존 설정 영역에 송신 켜기 항목 하나(디자인 체계 유지)
- 설정 저장(Iron.Core) — `flux.sendEnabled`
- `src/Iron.App/Hosting/RealProbe.cs`, `tools/ci/Compare-WindowPerf.ps1` — 송신 진단, 켬/끔 비교
- `.github/workflows/iron-stage2-integration.yml` — 송신기 시험

## 7. 실기 검증 계획 (각 단계 별도 승인)

| 단계 | 내용 | PC 변경 | 통과 기준 |
|---|---|---|---|
| **V0 읽기 전용 조사** | `2022:0522` HID 인터페이스 수, `OutputReportByteLength`, Usage Page(접근 권한 0으로만 열기), iUnity 프로세스·서비스 이름·경로·시작 유형 | 없음 | 송신 대상 인터페이스 정확히 1개, iUnity 이름 확정 |
| **V1 판독 시험** | 사용자가 직접 iUnity를 종료한 상태에서 IRON 시험 명령으로 순서대로 보냄: `12.3/45.6` → `EE/45.6` → `99.9/0.0` → 송신 중지 후 60초 관찰 → 사용자가 iUnity 재시작 | iUnity 수동 종료·재시작(사용자 조작) | 표시값 일치, `EE` 표시 형태, **송신 중지 후 동작 확인**(마지막 값 유지 여부 → 종료·값 없음 정책 확정), iUnity 정상 복귀 |
| **V2 충돌** | iUnity 실행 중 IRON 송신 켬 | 없음 | `Conflict` 상태, 핸들 미보유(IRON 진단), 화면은 iUnity 값 그대로 |
| **V3 수명주기** | 송신 중 IRON 종료·재시작, 장치 관리자 조작 없이 가짜 전송으로 분리·재연결·절전 경로 시험. 실제 USB 분리·절전은 사용자가 원할 때만 | 없음(선택 시 사용자 조작) | 핸들·스레드 누적 없음, 3초 안에 종료 |
| **V4 성능** | 같은 부하(유휴 + 고정 부하)에서 IRON 송신 끔 / 켬을 교차 3회씩 10분, `Compare-WindowPerf.ps1` | 없음 | 전체 CPU 기준 평균 차이 **≤ 0.5%p**(단일 코어 환산도 함께 보고), 핸들·메모리 증가 없음 |
| **V4b iUnity 비교** | IRON 송신 끔 상태에서 iUnity(프로세스 + 서비스)의 CPU·메모리를 같은 시간 측정(읽기 전용) | 없음 | 비교표 제출(iUnity는 팬·조명 기능도 있어 1:1 비교 아님을 명시) |
| **V5 WireView 공존** | V1~V4 전 과정에서 WireView2 실행 | 없음 | WireView2 PID·시작 시각 유지, 값 계속 갱신, HWiNFO 수집 영향 없음 |
| (선택) **V6 공식 송신 캡처** | USBPcap로 iUnity 송신 캡처 → 헤더·주기 대조 | **필터 드라이버 설치** | 사용자 별도 승인 시에만 |

CI(장치 없음)에서는 가짜 전송으로 상태 머신·종료·충돌·값 없음 시험과 송신기 단독 CPU 비용을 측정합니다.

## 8. 위험과 미확인 사항

1. 송신이 끊겼을 때 화면이 마지막 온도를 계속 보여 준다면, IRON 비정상 종료 시 **고정된 온도가 실제 값처럼 보입니다.** 이것은 V1에서 반드시 확인해야 하며, 결과에 따라 종료·값 없음 정책을 정합니다.
2. iUnity의 정확한 프로세스·서비스 이름은 확인되지 않았습니다(V0).
3. 공식 프로토콜 대조는 V6(선택) 없이는 불가능합니다. 커뮤니티 구현 다수가 같은 배치로 동작한다는 것이 현재 근거의 전부입니다.
4. HWiNFO 없이 CPU 온도를 얻는 방법은 1단계에 없습니다.
