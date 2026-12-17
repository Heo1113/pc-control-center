# FLUX PRO 온도 표시 및 이전 검증 기록

현재 개발본은 [사용 설명서](../IRON_FINAL_WPF.md)에 따라 선택적으로 온도를 송신합니다. 아래 내용은 이전 시험 기록입니다. V0·V1 스크립트는 실행할 필요가 없습니다.

## 이전 보류 결정

상태: **보류** (2026-12-09). 사용자 결정에 따라 V1 실기 송신은 진행하지 않으며, 기존 V1 송신 승인은 **철회**되었습니다.
iUnity 서비스는 비활성(Disabled) 상태로 두고, WireView는 공식 WireView2 프로그램을 계속 사용합니다.
IRON의 FLUX PRO 관련 코드(`src/Iron.App/Presentation/DeviceViewModels.cs` 등)는 삭제하지 않고 기본 화면에서만 숨깁니다.

재개할 때는 아래 자료부터 다시 검토하고, 실기 송신은 새 승인을 받은 뒤에만 실행합니다.

## 구성

| 경로 | 내용 |
|---|---|
| `FLUX_PRO_설계검토.md` | 프로토콜 조사·설계 검토 |
| `v0/Invoke-IronFluxV0.ps1` | V0 읽기 전용 실기 조사 스크립트 |
| `v0/FLUX_PRO_V0_결과_V1_승인안.md` | V0 결과 판정(통과)과 V1 승인안 |
| `v0/v0.redacted.json` | V0 실측 결과. WireView USB 일련번호와 HID 인스턴스 ID를 가렸습니다 |
| `v1/Invoke-IronFluxV1.ps1` | V1 시험 스크립트(송신 기능 포함, **실행 금지 상태**) |
| `v1/FLUX_PRO_V1_시험스크립트_제출.md` | 패킷·순서·중단 조건·복구 절차 |
| `v1/pc-selftest-37.txt` | 실기 PC 사전 검증(송신 없이) 37/37 통과, 종료 코드 0 |
| `v1/cloud-selftest-37.txt`, `v1/selftest-output.txt` | 클라우드 자가 검증 출력 |
| `v1/harness/` | 모의 하네스 29/29 |
| `v1/compile-check/`, `v1/packet-compare/` | C# 5 컴파일 확인, 패킷 비교 |

## 실측 사양 요약 (V0)

- HID 인터페이스 1개: VID 0x2022 / PID 0x0522, UsagePage 0xFF00, Usage 0x0001, 입력·출력 보고서 65바이트, Report ID 미사용.
- 패킷: `55 AA 01 01 06` + CPU(십·일·소수 첫째) + GPU(십·일·소수 첫째) + 체크섬(0..10 합의 하위 바이트). 값 없음 = `EE EE EE`.
- Windows 쓰기 = `0x00` + 12바이트 + 0 52바이트.

## 해시

`.gitattributes`로 줄바꿈 변환을 끄고 원본 바이트를 그대로 보존합니다.

| 파일 | SHA-256 |
|---|---|
| `v1/Invoke-IronFluxV1.ps1` | `85ca1413e06ff37923a9cdfea50939984433e9e250b9d4c33bbdf1b7279f4435` (사전 검증 때와 동일) |
| `v1/harness/Mock-V1.Tests.ps1` | `da10902c50e75ada67e7792596a9ad25cdaa9ba8a90916130159c99d27b19aae` |
| `v0/Invoke-IronFluxV0.ps1` | `073e5b2fbb660328060c19080926fb9fdb8b901894e2032e92906fab83ba9186` (LF 원본) |

- PC에서 보고된 V0 스크립트 해시 `8d454a8c…`는 PC에 저장된 CRLF 사본의 값으로 추정되며, 이 저장소에서는 확인할 수 없습니다.
- 원본 `v0.json`(SHA `e96d20a4…`)은 일련번호를 포함하므로 저장소에 넣지 않았습니다. `v0.redacted.json`의 해시는 원본과 다릅니다.
