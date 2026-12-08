# 디스크 목록 캐시 신선도 (RC3.5, e078c35 이후)

실행 20(e078c35)의 실기 대조와 디스크 대응은 통과했습니다. 남은 결함은 `DiskInventoryCache`의 신선도 하나였고, 이번 수정은 그 범위로 한정합니다.
센서 매핑, 센서 타입 검증, 한국어 매핑, SATA 혼입 방지 규칙(JS·C# 모델)은 바꾸지 않았습니다.

## 수정 전 결함 (e078c35)

| 결함 | 원인 | 결과 |
|---|---|---|
| 같은 그룹이면 영원히 다시 읽지 않음 | 다시 읽는 조건이 "그룹 변경 또는 직전 실패"뿐 | 같은 이름의 드라이브가 다른 버스로 바뀌어도(17→11, 11→17) 처음 목록으로 계속 판정 |
| 그룹이 바뀌었는데 60초가 안 지났으면 이전 목록 사용 | 최소 간격 60초 동안 이전 목록을 그대로 반환 | 분리·재연결 직후 최대 60초간 이전 대응으로 NVMe를 셈 |
| Windows 장치 변경·절전 복귀를 반영하지 않음 | 무효화 경로 없음 | 위와 같음 |
| 일부 디스크를 질의하지 못해도 성공으로 처리 | 리더가 열지 못한 디스크를 건너뜀 | 같은 모델의 남은 하나가 유일해 보여 NVMe로 확정될 수 있음 |
| 동시 호출·종료 경합 | 잠금 없음, 종료 후에도 읽기 가능 | 중복 조회 가능, Dispose 뒤 조회 가능 |
| 진단 없음 | — | 캐시 나이·사유를 볼 수 없음 |

## 수정 후 규칙

- **TTL 60초:** 같은 드라이브 그룹이어도 60초가 지나면 Windows 디스크 목록을 다시 읽습니다. 1초 폴링이면 12시간에 720회입니다.
- **무효화:** HWiNFO 드라이브 그룹이 바뀌거나, 창이 `WM_DEVICECHANGE`(장치 변경)·`WM_POWERBROADCAST`의 `PBT_APMRESUMEAUTOMATIC`/`PBT_APMRESUMESUSPEND`(절전 복귀)를 받으면 목록을 무효화합니다. 기존 창 메시지 훅(`MainWindow.WndProc`)을 그대로 씁니다.
- **최소 간격 5초:** 무효화된 뒤 직전 읽기와 5초 이상 떨어져 있으면 바로 읽습니다. 5초가 안 됐으면 읽을 때까지 **빈 목록과 사유**를 돌려줍니다. 이전 목록은 쓰지 않으므로 그 몇 초 동안 NVMe는 N/A(`BUS_UNCONFIRMED`, 사유 "디스크 목록 갱신 대기")입니다. 장치 변경 메시지가 한 번에 수십 개 와도 읽기는 한 번입니다.
- **실패·불완전:** 읽기 실패나 일부 디스크 질의 실패(`디스크 목록 불완전: 디스크 장치 N개 중 M개를 질의하지 못함`)이면 어떤 드라이브도 NVMe로 세지 않고, 15초 뒤 다시 읽습니다. TTL에서 실패해도 이전 목록으로 돌아가지 않습니다.
- **동시성·종료:** 읽기는 잠금 안에서 한 번에 하나입니다. 동시에 부른 호출은 그 결과를 같이 씁니다. `Invalidate`는 잠금 없이 표시만 하므로 UI 스레드가 읽기를 기다리지 않습니다. `HwInfoRestSource.Dispose`가 캐시를 닫고, 그 뒤에는 읽지 않습니다.
- **진단:** 탐침(`probe.json`)의 `diskCache`에 나이(초), 마지막 결과, 조회 횟수, 마지막 조회 사유, 무효화 횟수, 대기 중인 사유, 마지막·최대 조회 시간(ms)을 남깁니다. 일련번호는 넣지 않습니다.

## 회귀 시험 (`tests/Iron.Stage2.Tests/DiskInventoryCacheTests.cs`, 가상 시계)

픽스처는 `real_ko`(C: 디스크 0 최대 43 °C, G: 디스크 1 최대 38 °C, 둘 다 NVMe)입니다. NVMe 최대값이 43이면 C:가 NVMe로 셈, 38이면 G:만, null이면 아무것도 세지 않음입니다.

| 시험 | 조건 | 수정 후 기대 |
|---|---|---|
| `SameGroup_Bus17To11_IsSeenAtTheTtl` | 같은 그룹, t=10에 C: 버스 17→11 | t=59까지 43, t=60에 38(`NOT_NVME`), 사유 TTL |
| `SameGroup_Bus11To17_IsSeenAtTheTtl` | 반대 방향 | t=60에 43 |
| `SameGroup_BusChange_WithDeviceEvent_IsSeenOnTheNextRead` | 버스 변경 + 장치 변경 알림 | 다음 읽기에 38 |
| `EventWithinTheGap_CountsNothingUntilTheListIsReadAgain` | 첫 읽기 직후 절전 복귀 | t=1~4 null(갱신 대기), t=5 38 |
| `RemoveAndReconnect` | C: 제거 후 SATA 포트로 재연결 | 제거 즉시 38, 재연결 즉시 `NOT_NVME` |
| `ReconnectedWithinTheGap_OldListIsNotUsed` | t=1에 제거, t=5에 읽은 뒤 t=6에 재연결 | 4초간 null, 그 뒤 `NOT_NVME` |
| `GroupChangeThenBack` | 그룹이 잠시 빠졌다가 복귀 | 복귀 뒤 이전 대응 사용 안 함, 5초 뒤 새 목록 |
| `TtlBoundary` | 59.9초 / 60.0초 | 1회 / 2회 |
| `FailureThenRecovery` | 두 번 실패 후 성공 | t=0, 15 실패(null), t=30 43 |
| `FailureAtTheTtl_DoesNotKeepTheOldList` | TTL 읽기 실패 | 이전 목록으로 돌아가지 않음(null), 15초 뒤 복구 |
| `IncompleteList_CountsNothing` | 불완전 목록 | NVMe 없음, 사유에 "불완전" |
| `TwelveHours_SameGroups` | 1초 폴링 12시간 | 720회, 최대 나이 59초 |
| `TwelveHours_EventStorms` | 10분마다 장치 변경 20개 | 720~792회(폭주마다 1회 추가), 무효화 1440회 기록 |
| `OneHourThroughTheSource` | 실제 HWiNFO 클라이언트로 1시간 | 61회, 나이 < 60초, 값 계속 43 |
| `ConcurrentCallers_OneRead` | 오래된 목록에 8개 동시 호출 | 읽기 1회, 같은 결과 |
| `Close_StopsReads_AndARunningReadEnds` | 읽는 중 닫기 | 진행 중 읽기만 끝나고 새 읽기 없음 |
| `SourceDispose_NoReadAfterwards` / `InvalidateBeforeTheFirstRead_IsHarmless` / `NoDriveGroup_NoRead_EvenWhenInvalidated` | 종료 후, 첫 읽기 전, 그룹 없음 | 추가 읽기 없음 |
| `DiagnosticsAreInProbeShape` | 진단 필드 | 8개 필드, 일련번호 없음 |
| `RealWindowsReadCost` | Windows에서만 실제 조회 30회 | 중앙값·p95·최대(ms)를 `disk-read-cost.json`에 기록, CI가 출력 |

기존 `SensorTypeAndDriveBusTests`의 두 시험은 새 규칙(TTL 60초, 그룹 변경 시 5초 간격, 실패 재시도 15초)에 맞게 바꿨습니다.

## 수정 전후 재현 (Linux, 같은 시험 파일)

수정 전 재현은 e078c35의 `DiskInventoryCache.cs`에, 컴파일을 위해 새 멤버(`Invalidate`, `Close`, `Status`)를 아무것도 하지 않는 형태로만 붙여 돌렸습니다.

- 수정 전: 151개 중 **19개 실패**
- 수정 후: 151개 **모두 통과**

수정 전 실패 중 행동 결함을 보여 주는 것:

| 시험 | 수정 전 관찰 |
|---|---|
| `SameGroup_Bus17To11_IsSeenAtTheTtl` | t=60에도 43(SATA로 바뀐 C:를 계속 NVMe로 셈) |
| `SameGroup_Bus11To17_IsSeenAtTheTtl` | t=60에도 38 |
| `SameGroup_BusChange_WithDeviceEvent_IsSeenOnTheNextRead` | 알림 뒤에도 43 |
| `EventWithinTheGap_CountsNothingUntilTheListIsReadAgain` | 무효화 뒤에도 이전 목록으로 43 |
| `ReconnectedWithinTheGap_OldListIsNotUsed` | 재연결 직후 이전 목록으로 43 |
| `RemoveAndReconnect`, `GroupChangeThenBack` | 그룹이 바뀌어도 60초 전이라 다시 읽지 않음(읽기 1회) |
| `FailureAtTheTtl_DoesNotKeepTheOldList` | TTL이 없어 t=60에도 처음 목록으로 43 |
| `TwelveHours_SameGroups`, `TwelveHours_EventStorms`, `OneHourThroughTheSource` | 12시간 동안 읽기 1회(갱신 없음) |
| `TheDiskListIsReadOnceNotOnEveryHwInfoRead`, `AFailedDiskListIsRetriedEvery15Seconds...` | 새 간격(5초·15초)에서 다시 읽지 않음 |
| `ConcurrentCallers_OneRead` | 같은 그룹이라 61초 뒤에도 다시 읽지 않음(TTL 없음) |

나머지 실패(`TtlBoundary`, `FailureThenRecovery`, `DiagnosticsAreInProbeShape`, `Close_...`, `InvalidateBeforeTheFirstRead_...`)는 수정 전에 진단·종료 기능이 없어서 생긴 실패입니다. 결함 재현이라기보다 기능 부재를 보여 줍니다.

## 한계

- `WM_DEVICECHANGE`와 절전 복귀는 가상 경로(`InvalidateDiskList`)로만 시험했습니다. 실제 디스크 분리나 절전은 하지 않았습니다(금지 범위).
- 무효화 메시지는 IRON 창의 메시지 훅으로 받습니다. 창 없이 도는 탐침(`--probe`)은 TTL과 그룹 변경으로만 갱신됩니다.
- 장치 변경 알림 뒤 5초 안에는 NVMe가 잠깐 N/A입니다. 잘못된 값을 보이는 것보다 N/A가 낫다는 판단입니다.
- 실제 조회 비용은 CI 러너에서 측정합니다. 사용자 PC의 비용은 키트의 탐침 `diskCache.LastLoadMs`/`MaxLoadMs`로 확인할 수 있습니다.
