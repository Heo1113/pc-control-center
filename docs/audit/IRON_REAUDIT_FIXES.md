# IRON 독립 재감사(e761afe) 잔여 결함 수정

기준: `fix/iron-stage2-audit` d5ff366(코드는 e761afe). 작업 브랜치: `fix/iron-stage2-reaudit`. main 병합 없음, 정본 문서 변경 없음.
제외(이번 범위 아님): FLUX PRO 송신, iUnity 충돌 보호, WireView 직접 USB, 설정 저장, 3개 이상 GPU 카드, 신규 센서 화면.
재현 시험: `docs/audit/repro-e761afe/` (수정 전 5/5 재현, 수정 후 0/5). CI 필수 조합: 워크플로의 `reaudit` 작업.

| 결함 | 원인 (d5ff366) | 수정 | 시험 · CI 필수 조건 |
|---|---|---|---|
| IRON-01 신선도 | 요청 실패 때마다 `Tracker`를 새로 만들어 정지 시각이 "새 측정"이 됨(정지 + 503 4회마다 → 측정 7회, `Synthetic`, SDB 7회). 역행 1회로 재시작 확정. 값·상태를 따로 게시 | `MeasurementClock`: 소스 수명 동안 하나. 오류·타임아웃·재연결·SDB 재조회는 시계를 건드리지 않음. 재시작은 과거 시계의 서로 다른 증가 시각 3회, 또는 재연결 뒤 센서 목록이 바뀐 상태의 역행일 때만 확정(세대 +1). SDB는 연결 단절·KeyNotFound·연속 3회 실패에서만 재조회. 값·상태·측정 번호를 불변 스냅샷 하나로 게시. **값 표시 ⇔ Live/Synthetic** 보장(실패 1회 직후 "Stale인데 값 표시"도 이번에 발견해 수정) | `MeasurementClockCombinationTests`(정지 × 503/잘린 JSON/연결 단절/전부, 역행 1회, 재시작 확정, 재시작 후 정지, 순서 역행, 동시 읽기) — 매 폴링 불변식 검사. CI: `Test-HwInfoCombinations.ps1` 7개 시나리오 30개 검사(실제 `--probe-real`) |
| IRON-02 핀 경고 | UI가 SampleId가 바뀌기만 하면 연속으로 셈(1·3·5 → 경고) | 공급자가 측정마다 `PinRun` 유지: 같은 세대, 6핀 완전, 측정 시각 간격 ≤ 관측 주기 × 1.5일 때만 연속. 주기를 모르면(간격 2개 미만) 연속 불인정. 실패·정지·세대 변경·불완전 6핀이면 끊음. UI는 이 연속 측정만 평가(화면 주기와 무관). 공급자 값이 없으면 번호가 정확히 +1일 때만 셈 | `PinRunTests`, `Reaudit02_*`(1·1·1, 1·3·5, 1·2·4·5·6, 역행, 화면 주기 3배, 기준 변경). CI: `pin-gap`(최대 연속 1), `clean`(3 도달) |
| IRON-05 실측 장치 표시 | 실측에서 `--usb-released`를 그대로 적용. 트레이 메뉴가 `ToggleUsb()`를 직접 호출해 실측에서도 해제됨(이번에 발견). 펌웨어 "v05", 포트 "IRON 조회 중"을 고정 표시 | `--usb-released`·`--mock-state`를 실측(`--source real`/`--probe-real`)과 함께 주면 거부(창 없는 실행은 `options-error.txt`, 종료 2). 실측에서는 뷰모델이 포트 변경을 거부, 트레이 항목 비활성. 펌웨어 "확인 안 됨 — 직접 USB 통신 미구현", 포트 "IRON은 COM 포트를 열지 않음 — HWiNFO가 읽음 (소유 프로그램 확인 안 됨)". 모의 화면 문구는 그대로 | `Reaudit05_*` 4건. CI: 세 가지 조합이 종료 2로 거부되는지 |
| IRON-08 수명 | Start의 disposed 확인과 스레드 등록이 Dispose와 직렬화되지 않음(시작 안 된 스레드 Join, 해제된 토큰 접근으로 프로세스 종료) | `Stage2Collector`·`HwInfoRestSource`에 수명 잠금. 스레드는 시작 뒤 목록에 추가, Dispose는 잠금 안에서 목록 복사 후 밖에서 취소·대기 | `LifecycleRaceTests`(300회 경합). CI: 20회 반복 |
| IRON-08 식별 해석기 (CI에서 발견) | Windows CI의 경합 시험에서 `ProcessIdentityResolver`가 2초 대기 뒤 CancellationTokenSource를 해제하고, 늦게 돈 작업 스레드가 반복마다 `_stop.Token`을 읽다 처리되지 않은 ObjectDisposedException으로 프로세스 종료(Linux는 해석기를 만들지 않아 드러나지 않음) | 토큰을 생성 시 한 번만 잡아 작업 스레드에 전달, 모든 작업 스레드가 끝났을 때만 소스 해제 | `DisposeWhileAWorkerOutlastsTheJoinNeverEndsTheProcess`(수정 전 코드: 시험 호스트 종료 재현, 수정 후 통과). CI: 이름 지정 실행 + 전체 식별 시험 |
| IRON-11 RC3 시험 | 일반 합성 시험의 SDB에 WireView가 있어, WireView2 실행 중인 PC에서 수집기가 종료 5 | 모의 서버 `--no-wireview`로 일반 시험 분리. 충돌 보호 시험은 Windows(python 사본 `WireView2.exe`)까지 확대 | CI: WireView2 실행 중 RC3 전체 통과 + 보호 시험 실행 확인 + WireView2 프로세스 생존 확인 |
| IRON-12 재현성 | 게시가 체크아웃의 bin/obj(일반 빌드·시험 이력)를 재사용할 수 있음. Linux에서는 이력 차이가 재현되지 않아 Windows 원인은 확정하지 못함 | `iron-publish.ps1`이 `artifacts/iron-publish`(먼저 비움)에서 `--artifacts-path`로 매번 처음부터 빌드 → 이력과 무관. 보장 범위: 같은 커밋 + 같은 .NET SDK(BUILD-INFO.txt) | CI: A(빌드·시험 후 이 체크아웃) · B(새 체크아웃) · C(공백·한글 경로 + Release/Debug 빌드·시험·일반 게시 이력) EXE·ZIP 해시 일치 |
| 공백 경로 | `Start-Process -ArgumentList`가 공백 경로를 두 인수로 나눔 | `Join-ProcessArguments`(Windows 명령줄 규칙으로 인용). `Collect-Results.ps1`은 `-LiteralPath` | 인용 함수 9개 사례 역파싱 확인. CI: 공백·한글 경로에서 Windows PowerShell 5.1로 탐침·연속 실행·분석·묶음 |

## 남은 한계 (사실 그대로)

- IRON-12의 증분 이력 차이는 Linux에서 재현되지 않았습니다. 수정은 게시가 이력을 쓰지 않게 만든 구조적 조치이며, Windows에서의 보장은 CI 3경로 비교 결과로만 확인합니다.
- 재시작 확정에는 새 시계의 측정 3회(약 6초)가 필요합니다. 그동안 HWiNFO 값은 숨겨지고 상태는 Stale입니다(보수적 선택).
- 핀 경고는 HWiNFO 갱신 주기를 관측해야(측정 간격 2개) 연속을 인정하므로, 시작 직후 약 4~6초는 3회 연속 경고가 나지 않습니다.
- 사용자 PC 실기(실제 HWiNFO·WireView) 재확인은 최신 검증 키트로 진행해야 합니다.

## CI 결과 (실행 15, a103abb, Windows 러너)

실행 15의 7개 작업(Linux, HWiNFO RC3.2, 재감사 필수, 회귀, 창 자원 비교, 20분 실데이터, 일반 사용자 측정)이 모두 성공했습니다.

필수 `reaudit` 작업의 모든 단계가 통과했습니다. 수정 전(d5ff366) 값은 같은 작업에서 보고용으로 함께 실행한 결과입니다.

| 조건 | d5ff366 (수정 전) | 이 브랜치 (수정 후, 필수) |
|---|---|---|
| 정지 + 503 4회마다 (재감사 사례) | 끝 상태 `Synthetic`, 측정 7회, SDB 6회 | 12초 이후 `Stale`·값 숨김, 측정 1회, SDB 1회 |
| 정지 + 503·잘린 JSON·연결 단절·순서 역행 | 끝 상태 `Synthetic`, 측정 5회, SDB 9회 | 12초 이후 `Stale`·값 숨김, 측정 번호 고정, 세대 0 |
| 재시작(1시간 과거 시계) / 단일 역행 / 재시작 후 정지 | (시계 기록 없음) | 세대 1 확정 / 세대 0·역행 1회 폐기 / 미확정·`Stale` |
| 503 2회마다(핀 연속 불가) / 정상 | (시계 기록 없음) | 최대 연속 1 / 3 도달 |
| 모든 시나리오 매초 | — | 값 표시 ⇔ Live/Synthetic, 측정 번호 역행 없음 (조합 검사 30/30) |
| `--probe-real --usb-released` 등 3종 | 종료 0(수락) | 종료 2, `options-error.txt`에 거부 사유 |
| WireView2 실행 중 RC3 시험(한국어 CLI) | `test_collect_against_mock_server` 실패(5 != 4) | 16개 중 15개 통과·1개 건너뜀(Stage 1 소스 경로 미지정), 충돌 보호 시험 실행·통과, WireView2 프로세스 유지 |
| 공백·한글 경로 키트(PowerShell 5.1) | `Run-IronProbe.ps1` 멈춤(경로가 공백에서 잘려 옵션 오류 대화상자) | 탐침·연속 실행·분석·묶음 모두 성공 |
| 패키지 3경로(이력·공백 포함) | 이 러너에서는 이력 있음/없음 같은 해시(재감사의 차이는 재현되지 않음) | A·B·C EXE `c2792bda…`, ZIP `fc8c3191…` 일치 |
| IRON-08 경합 | — | 300회 경합 × 20회 통과, 식별 해석기 Dispose 경합 시험 통과 |

기존 디자인: 187d533 대비 이름 칸 밖 변경은 매 실행 0(승인된 8개는 이전 감사 수정분)입니다. 실행마다 달라지는 화면 1개(processes-normal)는 실행 13에도 있던 기존 현상입니다.

## a103abb 독립 검증 잔여 항목 수정

| 항목 | 원인 | 수정 | 검증 |
|---|---|---|---|
| IRON-02 잔여: 버린 응답이 핀 연속 구간을 끊지 않음 | `Accept`의 `ClockVerdict.Invalid`·`Behind` 분기가 폐기 사유만 게시하고 반환(HTTP 실패 분기만 `_pins.Break()`) | 응답을 잃거나 버리는 모든 경로(HTTP 오류·시간 초과·잘린 본문·RS/TS/RE 순서 위반·시각 없음·역행)가 같은 `EndPinRun()`으로 연속 구간을 끊고, 게시된 연속 길이도 즉시 0. 측정 시계(마지막 확정 시각·세대·번호)는 건드리지 않음. 이미 켜진 경고는 마지막 확정 측정(6핀)이 기준 초과인 동안만 유지 | `DroppedFramePinRunTests` 12개(2 → 0 → 1, 역행·중복·재수신·재시작), `Residual02_*` 2개. CI 조합 `pin-disorder`(2번째 응답마다 순서 위반: 최대 연속 1), a103abb 보고용 비교 |
| 키트 경로 대괄호 | `Test-Path`·`New-Item`·`Get-Content`·`Set-Content`·`Import-Csv`·`Start-Process`·`Compress-Archive`가 경로를 와일드카드 패턴으로 읽음 | 키트 스크립트 5개(탐침·연속 실행·분석·묶음·탐침 점검)가 `-LiteralPath`와 .NET(폴더 생성, 프로세스 시작, ZIP)만 사용. 안내서에 대괄호 폴더는 `Set-Location -LiteralPath` | CI: `C:\IRON 검증 키트 [15] …\결과 [1]`에서 PowerShell 5.1·7 각각 탐침·탐침 점검·연속 실행·분석·묶음(이후 필수, a103abb 스크립트 보고용) |

수정 전후 재현: `docs/audit/repro-a103abb/results.md`.

### CI 실행 16 (5189728) — 잔여 항목 수정 전후

7개 작업 모두 성공. 필수 재감사 작업에서 `DroppedFramePinRunTests` 12개·`Residual02` 2개 포함 전체 통과.

| 조건 | a103abb (보고용) | 5189728 (필수) |
|---|---|---|
| `pin-disorder`(2번째 응답마다 순서 위반) | 최대 핀 연속 3 (FAIL) | 최대 1, 응답 폐기 중에도 시계 진행·세대 0 (PASS) |
| 키트 `C:\IRON 검증 키트 [15] …` PowerShell 5.1 | 탐침 종료 1 "Iron.App.exe 없음", 연속 실행·묶음도 실패 | 탐침·점검·연속 실행·분석·묶음 모두 성공 |
| 같은 경로 PowerShell 7 | 같은 실패 | 모두 성공 |
| HWiNFO 조합 전체 | — | 34개 통과, 0 실패 |

## HWiNFO 8.61-6135 한국어 실측 대조 — 센서 매핑

CPU Enhanced 그룹 누락과 SDB(영어)·read(한국어) 이름 차이로 Tctl·패키지 전력·NVMe가 비던 결함의 수정: `docs/audit/repro-real-hwinfo/results.md`.

## 실행 17 재대조의 재현 결함 — 센서 타입, SATA의 NVMe 집계

3847c29의 실제 30초 재대조는 통과했습니다. 다만 합성 입력으로 두 결함이 재현되었습니다. 수정과 전후 비교는 `docs/audit/repro-real-hwinfo/types-and-drive-bus.md`에 있습니다.

1. **센서 타입:**
   - 문자열 eType을 누락으로 처리했습니다.
   - type 키 없는 리딩과, type 키 4에 W인 리딩을 받아들였습니다.
   - 정확한 이름 매칭에는 type 검사가 없었습니다.
2. **NVMe 집계:** S.M.A.R.T. 그룹을 모두 NVMe로 셌습니다. NVMe 43과 SATA 65가 함께 있으면 65가 되었습니다.

CI 실행 20(e078c35): 7개 작업이 모두 성공했습니다. 실제 Iron.App.exe의 `runner_disks` 결과는 3847c29가 NVMe 65 °C(시험용 VHDX를 NVMe로 셈), 이 브랜치가 43 °C였고, 확인 항목은 69 통과 / 0 실패입니다. 키트 id 16022741141, Iron.App.exe SHA-256 d4f9c6f9d54a22ce41d27e907dd76ad75611275e237ba8cb012f37f6ead4fa6d.

## 실행 20(e078c35) 이후 — 디스크 목록 캐시 신선도

- 같은 그룹에서도 60초 TTL로 다시 읽고, 그룹 변경·장치 변경·절전 복귀 뒤에는 이전 목록을 쓰지 않도록 고쳤습니다.
- 불완전하거나 실패한 목록에서는 NVMe를 확정하지 않습니다.
- 수정 전 151개 중 19개 실패, 수정 후 모두 통과. 규칙·시험·한계는 `repro-real-hwinfo/disk-cache-freshness.md`에 있습니다.

## run 21(0a5f8a1) 잔여 결함 — 디스크 목록 캐시 일관성

- 그룹 전부 소실·복귀, 조회 중 무효화, 정체된 조회 중 종료를 고쳤습니다(무효화 세대 번호, 단일 게시 지점, 별도 작업에서 조회).
- 수정 전 167개 중 14개 실패(1개는 부수 실패), 수정 후 모두 통과. 자세한 내용은 `repro-real-hwinfo/disk-cache-freshness.md`의 run 21 절에 있습니다.
