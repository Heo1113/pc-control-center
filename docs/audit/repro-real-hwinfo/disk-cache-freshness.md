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
- 무효화 메시지는 IRON 창의 메시지 훅으로 받습니다. 창 없이 도는 탐침(`--probe`)은 TTL과 그룹 변경(그룹 전부 소실 포함)으로만 갱신됩니다.
- 장치 변경 알림 뒤 5초 안에는 NVMe가 잠깐 N/A입니다. 잘못된 값을 보이는 것보다 N/A가 낫다는 판단입니다.
- 실제 조회 비용은 CI 러너에서 측정합니다. 사용자 PC의 비용은 키트의 탐침 `diskCache.LastLoadMs`/`MaxLoadMs`로 확인할 수 있습니다.

## run 21(0a5f8a1) 잔여 결함 수정

사용자 검증(run 21)에서 `independent-edge-cases.json`으로 재현된 세 결함과, 그와 직접 관련된 동시성만 고쳤습니다. TTL 60초, 최소 간격 5초, 실패 재시도 15초는 그대로입니다.

| 결함 | 원인 (0a5f8a1) | 수정 |
|---|---|---|
| 그룹이 모두 사라졌다가 같은 이름으로 돌아오면 TTL까지 이전 목록 사용 | 그룹이 없으면 `For`가 잠금 전에 반환해 변화를 기억하지 않음 | 그룹이 없어지면 조회는 하지 않되 목록을 무효화(사유 "드라이브 그룹 없음", 세대 +1). 돌아오면 5초 간격 규칙으로 다시 읽음. Windows 이벤트가 없어도 동작 |
| 조회 중 무효화돼도 그 결과가 한 프레임 `Live`로 게시 | 신호를 다음 폴에서야 처리 | **무효화 세대 번호**: 조회는 시작 시점 세대를 갖고, 끝났을 때 세대가 바뀌었으면 결과를 버림. 스냅샷 게시는 한 지점(`Publish`)으로 모으고, 프레임의 세대가 현재와 다르면 NVMe 분류만 빼고 게시. `InvalidateDiskList`는 같은 잠금 안에서 현재 스냅샷의 NVMe 분류도 즉시 뺌 |
| 정체된 조회가 `Dispose`를 막음(3.3초 이상) | `Close()`가 조회 잠금을 기다림, 취소·3초 대기는 그 뒤 | 조회는 별도 작업에서 돌고 잠금은 기록할 때만 잡음. `Close()`는 표시만 하고 즉시 반환. 기다리던 폴은 취소로 풀림. 늦게 끝난 결과는 쓰지 않음 |

추가 처리:
- **CPU·WireView·측정 시계 유지:** 무효화로 빠지는 것은 NVMe 최대값, NVMe 매핑 항목(`BUS_UNCONFIRMED`, 사유 "디스크 목록 무효화"), 드라이브의 NVMe 분류뿐입니다.
- **취소되지 않는 Windows 호출:** 호출자는 최대 10초(`ReadTimeout`)만 기다립니다. 그 뒤에는 오류 목록(NVMe 확정 안 함)을 쓰고, 조회가 끝날 때까지 새 조회를 시작하지 않습니다(중복·누적 없음). 늦게 끝난 결과는 버리고 15초 규칙으로 다시 읽습니다. 진행 중인 조회의 자원은 그 작업이 끝날 때 스스로 해제합니다.
- **게시 차단:** `Dispose`가 시작된 뒤에는 어떤 스냅샷도 게시하지 않습니다.
- **진단 추가:** `Generation`(무효화 세대), `Discarded`(버린 조회 수), `InFlightSeconds`(진행 중인 조회 시간), `Shutdown`("정상 종료" / "종료 제한 시간 초과 …", 진행 중 조회를 기다리지 않았는지).

### 회귀 시험 (`DiskCacheConsistencyTests.cs`)

사용자 파일 두 개(`fixtures/cache/run20-cache-cases.json`, `independent-edge-cases.json`, SHA-256은 증거 ZIP의 `SHA256SUMS.txt`와 같음)를 그대로 읽어 재생합니다.

| 시험 | 내용 | 결과(수정 후) |
|---|---|---|
| `Run20ChangeCases_NeverAnOldBus` | run 20 변경 8개 | 반환 A 버스 17, 11, N/A, 17, N/A, 17, 17, 11. Windows와 다른 버스는 한 번도 없음. 180초는 그룹 공백 뒤라 다시 읽음(조회 4회째) |
| `Run20FailureRecovery`, `RetryBoundary_14And15Seconds` | run 20 실패 3개, 14/15초 경계 | 0초 실패 → 59초 복구, 14초 오류 → 15초 복구 |
| `AllGroupsGoneAndBack_Cache` / `_Source_NoWindowsEvent` | 결함 1 | 11초에 다시 읽어 SATA(11), 이벤트 없이 38 °C |
| `InvalidatedDuringTheFirstRead_TheFrameShowsNoNvme_CpuStays` | 결함 2 (`inFlight` 시점 0·1·4·5초) | 0초 프레임 NVMe N/A·CPU 유지·`Live`, 1~4초 N/A, 5초 38 °C |
| `InvalidationAtEachPoint_NoOldNvmeAfterIt` ×5 | 조회 직전·도중·Windows 응답 직후·게시 직전·게시 후 | 무효화 뒤 43 °C 없음, CPU 값과 측정 순번 유지 |
| `ManyInvalidationsDuringOneRead_…` | 조회 중 무효화 50회 | 버린 조회 1, 새 조회 1 |
| `DisposeWhileTheReadHangs_…` | 결함 3, 반복 Dispose, 종료 뒤 결과 반환·재시작·무효화 | Dispose < 1초, 폴 `Stopped`, 늦은 결과 미게시, 조회 횟수 그대로 |
| `ReadOutlastsTheTimeLimit_…` | 제한 시간 초과 | 두 번째 조회 없음, 늦은 결과 미사용, 15초 뒤 새 목록 |
| `ShutdownPastTheTimeLimitIsRecordedApart` | 진단 구분 | "정상 종료" / "종료 제한 시간 초과" |
| `TwelveHours_StormsAndGroupGaps` | 12시간, 10분마다 이벤트 20개, 30분마다 그룹 공백 | 조회 720~816회, 쓴 목록 나이 < 60초 |

### 수정 전후 재현 (Linux, 같은 시험 167개)

수정 전 재현은 0a5f8a1의 `DiskInventoryCache.cs`·`HwInfoRestSource.cs`에, 컴파일을 위한 빈 멤버(`RecordShutdown`, 상태 필드)와 "게시 직전" 시점을 만들기 위한 시험용 지점(`BeforePublish`)만 붙여 돌렸습니다.

- 수정 전: **14개 실패**, 수정 후: **167개 모두 통과**(5회 반복 동일).
- 결함 재현: 그룹 소실·복귀(11초에 17 반환, 소스에서 43), 조회 도중·응답 직후·게시 직전·게시 후·첫 조회 중 무효화(43 °C 게시), 무효화 50회 동안 버린 조회 0, Dispose가 정체된 조회를 30초 기다림, 제한 시간 없이 10초 기다림, 닫기가 진행 중 조회를 기다림, run 20 변경 사례의 조회 횟수(180초 그룹 복귀 때 다시 읽지 않음).
- `ShutdownPastTheTimeLimitIsRecordedApart`는 수정 전에 종료 진단이 없어서 실패합니다(기능 부재).
- `OutageDoesNotPileUpRequests`(기존 시험)도 수정 전 전체 실행에서 실패했지만 단독 실행에서는 통과했습니다. 수정 전 코드가 시험 스레드를 30초씩 붙잡은 데서 생긴 부수 실패로 보입니다.

### 한계

- 장치 변경·절전 복귀·Windows 조회 정체는 가상 경로와 주입한 조회 함수로만 시험했습니다. 실제 디스크 분리와 절전 전환은 하지 않았습니다.
- 정체된 Windows 호출 자체는 취소할 수 없습니다. 그 호출이 끝나지 않으면 작업 스레드 하나가 프로세스 종료까지 남습니다(새 조회는 시작하지 않음).
- 탐침의 `probe.json`은 수집 중에 쓰므로 `Shutdown` 진단은 들어가지 않습니다. 창 앱과 시험에서 확인할 수 있습니다.

