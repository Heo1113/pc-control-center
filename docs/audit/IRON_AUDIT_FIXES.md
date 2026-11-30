# IRON Windows 감사 결함 수정 (fix/iron-stage2-audit, 기준 71f8af9)

감사 보고서(2026-11-30, Windows 11 실기)의 IRON-01~12를 기준 커밋 71f8af9에서 먼저 재현하거나 코드로 확인한 뒤 수정했습니다. 재현 테스트는 `docs/audit/repro-71f8af9/`에 있습니다. 71f8af9에서 통과하면 결함이 있다는 뜻이며, 결과는 `result-71f8af9.txt`(10/10 재현)에 있습니다.

| 결함 | 재현·근거 (71f8af9) | 수정 | 회귀 테스트 |
|---|---|---|---|
| IRON-01 HWiNFO 신선도 | R01: 같은 측정 시각 8초 → `Live`, 값 표시. CI: `--freeze-after-s 3` 탐침 비교 | RC3 Tracker로 HWiNFO "Timestamp ms" 판정. 6초 정지 → Stale, 값 숨김. 순서 위반 폐기. 역행(재시작) → 추적기 초기화. 합성 픽스처 → `Synthetic`. 측정 시각·측정 번호 전달 | `HwInfoFreshnessTests` 4건, CI 정지 재현 단계 |
| IRON-02 핀 경고 중복 | R02: 같은 프레임 UI 틱 3회 → 경고 `false,false,true` | `WireViewReading.SampleId`(HWiNFO 측정 번호). 새 측정만 셈, 누락·정상 시 초기화 | `AuditFixTests.Iron02_*` 4건 |
| IRON-03 REST 경계 | R03a https·사용자 정보 허용, R03b 302 리디렉션 추종 | http·루프백·사용자 정보 없음·경로 없음·8080 금지 검사. 리디렉션·프록시·압축 해제 끔. 3xx 오류. 8 MiB 상한 스트리밍 | `OnlyPlainLoopbackHttpIsAccepted` 6건, 리디렉션·초과 응답 실연결 |
| IRON-04 WDDM 0/실패 | R04: 읽지 못한 전용 메모리·엔진 → 0 | null 전달(표 "—", 정렬 뒤). 엔진 미수집 null, 수집·유휴 0. 일부 실패 → `Partial`. 카운터 실패로 빈 목록 → 사유 표시 | `WddmAndIdentityTests`, `Iron04_*` |
| 식별 ↔ WDDM 인스턴스 | R: 생성 시각 다른 PID에 이전 식별 부착 | FILETIME 생성 시각 일치 시만 부착. 미확인이면 실행 파일 이름 일치 시만 부착. 창의 식별 제공자도 같은 규칙 | `IdentityIsAttachedOnlyToTheSameProcessInstance`, `IdentityOfAnotherProcessInstanceIsNotShown` |
| IRON-05 실측 모드 장치 표시 | R05: 실측에서 F9로 모의 포트가 Releasing | USB 해제 명령 비활성(툴팁 사유). 출처 "HWiNFO REST". FLUX "송신 미지원" + Windows USB 존재(SetupAPI, 읽기 전용). WireView도 존재 표시 | `Iron05_*` 2건 |
| IRON-06 하드코딩 | R06: GPU 3개 → 카드 2·트레이 5080/5060 Ti·CPU (9800X3D)·필터 고정 | CPU 모델(Windows), GPU 이름(트레이·필터·전력·장치 화면), 필터 슬롯(NVML 이름, GPU 1개면 둘째 숨김), 보드 눈금(NVML 전력 한도 합, 없으면 막대 없음). 모의는 기존 이름 유지 | `Iron06_*` 2건 |
| IRON-07 주기·60초·저장 표시 | R07: 이력이 틱 60개(5 s 간격이면 300 s) | "화면 갱신 주기"(센서 주기 안내). 이력은 시간 기준 60초 슬롯(초당 최신값, 10 s 유지, 공백 유지). 저장 미구현을 설정 화면에 사실대로 표시 | `Iron07_*` 2건 |
| IRON-08 종료 경합 | 코드: Join(3 s) 결과 무시 후 resolver·CTS 해제 | 시간 초과 스레드 보고, 그 스레드가 쓰는 자원 미해제, 취소 후 게시 금지, Start 1회 | `ShutdownTests` 2건 |
| IRON-09 좁은 창 | 감사 증거: 960 DIP 이름 잘림, 125 % 배지 0.8 DIP 부족, 확장 헤더 대비 | Compact 960–1079·Full 1200–1399 DIP에서 숫자 열 축소(`Metrics.Tight.*`). 장치 배지 1 DIP 여유. 확장 헤더 글자색을 상위에서 상속 | CI 레이아웃 감사(960/1228/1280 × 100/125 %, 71f8af9와 비교) |
| IRON-10 CPU·SSD·전력 차이 | R10: 실측에서 GPU 0 − WireView 계산 | WireView 연결 GPU를 알 때만 NVML 보드 전력·차이 표시(실측 "연결 GPU 미확인"). HWiNFO CPU 패키지 전력 표시. SSD 툴팁에 전체 디스크·1024 단위 명시 | `Iron10_*`, `Iron06_NamesAndFilters…`(패키지 전력) |
| IRON-11 한국어 참조 테스트 | 감사: "0 Warning(s)" 문자열 검사, 포트 소유자 보호로 종료 1 | 경고는 빌드 자체 실패로(-warnaserror). Windows: python 소유 포트 → 1 시험, 합성 경로는 HWiNFO64.exe 사본 | CI: Windows에서 `DOTNET_CLI_UI_LANGUAGE=ko-KR`로 RC3 참조 테스트 |
| IRON-12 패키지 재현성 | 감사: 경로별 EXE 해시 다름, ZIP 시각 다름, Stage 2 안내 없음 | PathMap·ContinuousIntegrationBuild, ZIP 항목 정렬·커밋 시각 고정, BUILD-INFO.txt, `IRON_실측_사용법.md` 포함 | CI: 다른 폴더 재게시 → EXE·ZIP 해시 일치 |

## 적용하지 않은 것(대안·추가 승인 필요)

- **GPU 3개 이상 카드 표시**: 개요의 GPU 카드는 디자인상 2칸입니다. 3번째 GPU는 보드 합계·트레이·필터 계산에는 들어가지만 카드는 없습니다. 카드 목록을 동적으로 바꾸면 레이아웃이 바뀌므로, 승인 후 2칸일 때 픽셀이 같은 방식으로 제안합니다.
- **장치별 상태 LED**: NVML 실패 시 앱 상태가 "미연결"이 되는 규칙은 Stage 1 디자인입니다. 소스별 상태는 제목 표시줄 툴팁에 있습니다. LED 의미를 바꾸는 것은 디자인 변경이라 제안으로 둡니다.
- **설정 저장**: 사용자별 스키마, 원자적 교체, 손상 시 기본값, 이전 버전 마이그레이션이 필요한 신규 기능입니다. 이번에는 "저장하지 않음"을 사실대로 표시만 했습니다.
- **CPU 클럭, 드라이브별 용량·상태·쓰기율, DIMM**: RC3 매핑과 실기 SDB 인벤토리(G2)로 센서 이름을 확정해야 합니다. 신규 표시 항목이므로 G2 이후로 미룹니다.
- **단위 표기(GiB → "GB")**: Windows 작업 관리자와 같은 1024 단위를 유지하고 SSD 툴팁과 안내서에 명시했습니다. 화면 표기를 "GiB"로 바꾸면 모든 화면이 바뀌므로 제안으로 둡니다.
- **WireView 연결 GPU 선택**: 사용자가 연결 GPU를 지정하면 차이 계산을 다시 켤 수 있습니다. 새 설정 항목이므로 제안으로 둡니다.
- **FLUX PRO 송신, iUnity 감지·충돌 보호, WireView 직접 USB**: 별도 신규 기능 단계(이번 범위 밖)입니다. 실제 장치 상태와 문구만 바로잡았습니다.
- **SDK 버전 고정**: global.json은 저장소 전체 설정이라 바꾸지 않았습니다. BUILD-INFO.txt에 빌드 SDK를 기록하고, 같은 SDK 기준으로 재현성을 보장합니다.

## 화면 회귀 게이트

187d533 기준 "이름 셀 밖 불변" 게이트는 그대로입니다. 승인된 변경 화면만 차이를 보고하고 실패로 치지 않습니다.
- 설정 화면: IRON-07 문구(화면 갱신 주기, 센서 주기 안내, 저장 미구현, 핀 규칙).
- 장치 화면: IRON-09 배지 여백, 확장 헤더 글자색.

레이아웃 지적 수는 기준보다 늘면 실패합니다. 71f8af9 대비 화면 변화는 보고만 합니다.
