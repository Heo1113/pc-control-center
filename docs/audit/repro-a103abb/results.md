# a103abb 독립 검증 잔여 항목 — 수정 전후 재현

## IRON-02 잔여: 버린 응답이 핀 연속 구간을 끊지 않음

시험: `tests/Iron.Stage2.Tests/DroppedFramePinRunTests.cs` (실제 `HwInfoRestSource`, 시험용 HWiNFO 응답, HWiNFO 2초·IRON 1초 주기, 제1핀 8 A, 기준 7 A).
순서: 정상 측정 3회(주기 학습) → 요청 실패 1회 → 초과 2회 → **유효하지 않은 응답 1회** → 정상 시각의 초과 1회.

수정 전(a103abb 코드, 같은 시험 파일, Linux .NET 10): 12개 중 10개 실패.

| 입력 | 수정 전 연속 횟수 | 수정 후 |
|---|---|---|
| RS > TS (독립 검증 사례) | 2 → 2 → **3** (경고 켜짐) | 2 → 0 → 1 |
| TS > RE | 2 → 2 → **3** | 2 → 0 → 1 |
| 측정 시각 없음 | 2 → 2 → **3** | 2 → 0 → 1 |
| 이전 측정보다 과거 시각(역행) | 2 → 2 → **3** | 2 → 0 → 1 |
| HTTP 503 / 잘린 JSON / 연결 끊김 | 2 → 2 → 1 (경고는 안 켜졌지만 게시된 연속 길이가 0이 되지 않음) | 2 → 0 → 1 |
| 역행 2회 뒤 원래 시계 재개 | 연속 3 | 1 |
| 버린 직후 마지막 측정 재수신 → 같은 불량 프레임 재수신 → 새 측정 | 첫 단계에서 2(기대 0)로 실패, 이후 단계는 실행되지 않음 | 0 → 0 → 1 |
| 역행 3회로 재시작 확정 | 역행 중 2 유지 | 역행 중 0, 새 세대 첫 측정 1 |
| 같은 측정 반복(정상 폴링) | 2 유지 → 다음 측정 3 (통과) | 같음(반복은 세지도 끊지도 않음) |
| 측정 시각 정지 7초 | 값 숨김 → 다음 측정 1 (통과) | 같음(IRON-01 신선도 규칙 유지) |

모든 경우 측정 시계의 마지막 확정 시각·세대·측정 번호는 버린 응답 전후로 같고, 다음 새 측정에서 번호가 1만 늘어납니다.

수정 전 실행 출력(요약):

```
failed Iron.Stage2.Tests.DroppedFramePinRunTests.StepsBackThatEndInARestartStartTheNewGenerationAtOne (177ms)
  Expected: 0
  Actual:   2
failed Iron.Stage2.Tests.DroppedFramePinRunTests.TheOldSeriesResumingAfterStepsBackIsNotConsecutive (33ms)
  Expected: 1
  Actual:   3
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "cut-off JSON") (48ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 1]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "HTTP 503") (22ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 1]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "connection cut") (22ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 1]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "TS > RE") (26ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 3]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "older than the last measurement (step back)") (24ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 3]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "no measurement time") (27ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 3]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne(kind: "RS > TS (independent check)") (24ms)
  Expected: [2, 0, 1]
  Actual:   [2, 2, 3]
failed Iron.Stage2.Tests.DroppedFramePinRunTests.TheLastMeasurementReceivedAgainRightAfterADropDoesNotRestoreTheRun (25ms)
  Expected: 0
  Actual:   2
  total: 12
  failed: 10
  succeeded: 2
```

이미 켜진 경고: 버린 응답 뒤에도 마지막 확정 측정(6핀 모두)이 기준을 넘는 동안 유지되고, 최신 측정이 정상이거나 6핀이 갖춰지지 않거나 값이 숨겨지면 해제됩니다(`Residual02_ALatchedWarningIsReleasedOnlyByTheLatestMeasurement`). 버린 응답은 새로 경고를 켜지 않습니다(`Residual02_OverTwiceThenADroppedResponseThenOverCountsTwoZeroOne`).

## 키트 경로의 대괄호

수정 전(a103abb의 `Run-IronProbe.ps1`, PowerShell 7.x Linux, 키트 폴더 `검증 키트 [15]`):

```
Iron.App.exe 없음: …/brk/검증 키트 [15]/IRON-Stage2-Kit/scripts/../IRON/Iron.App.exe
```

수정 후 같은 폴더에서 탐침·연속 실행·분석·묶음이 모두 끝났습니다(Linux에서는 Iron.App.exe 대신 probe.json을 쓰는 시험용 실행 파일 사용). Windows PowerShell 5.1과 7의 실제 실행은 CI `Kit scripts from a path with [brackets], Korean and spaces` 단계가 이전(a103abb 스크립트, 보고용)과 이후(필수)를 함께 실행합니다.
