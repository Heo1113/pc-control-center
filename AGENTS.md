# PC Control Center — AI 작업 안내 (프로젝트 고유 정보)

이 파일은 이 저장소에만 해당하는 정보만 담는다. 공통 개발 규칙은 `dev-guard` 스킬(HANDOFF RC4 공통 정본)을 따른다.
dev-guard가 설치되지 않은 환경이면 최소한 다음을 지키고 사용자에게 알린다: 테스트를 약화·비활성화하지 않는다 / 승인 없이 commit·push하지 않는다 / 완료 전에 아래 품질 게이트를 실행하고, 실행하지 못한 검증은 미검증으로 보고한다.

## 기준 문서
- 구조: `README.md`, `docs/ARCHITECTURE.md` / 검증 현황·테스트 수: `docs/VERIFICATION.md` / 데이터 이전: `docs/MIGRATION.md` / Basalt: `docs/BASALT.md` / GPU 메모리: `docs/GPU_MEMORY.md`
- 이 저장소에는 `shared/NOW·DECISIONS·SOURCES`가 없다. 저장소 밖 정본이 필요하면 사용자에게 확인한다.

## 빌드·테스트
- SDK: .NET 10 (`global.json`), xunit v3 + Microsoft.Testing.Platform
- 빌드: `dotnet build PcControlCenter.slnx -c Release`
- 테스트: `dotnet test --project <프로젝트> -c Release --no-build` — 프로젝트 목록·영향 매핑은 `.quality-gate/policy.json`
- Windows 전용: `modules/windows-ai-operator/tests/WindowsAiOperator.UiaTests`와 `scripts/smoke-gui.ps1`은 실제 데스크톱을 조작한다. 사용자 PC에서는 허락 없이 실행하지 않는다(CI Windows 러너에서 실행).
- 정적 검사: `python scripts/module-manifest.py verify`, `python scripts/xaml-resource-check.py`
- 품질 게이트: `python scripts/quality-gate.py check --base origin/main --head WORKTREE`
- 로컬 영향 테스트 선택: `python scripts/quality-gate.py impacted --base origin/main --head WORKTREE` (애매하면 FULL을 고른다. CI는 항상 전체 회귀)

## 보호·영향 범위
- `modules/`는 원본 A·B·C·E에서 가져온 코드다(`modules/IMPORTS.json`에 원본 해시 기록). 불필요한 재작성·재포맷을 하지 않고, 바꾸면 해당 모듈 회귀와 통합 테스트를 실행한다. `IMPORTS.json`은 별도 승인 없이 고치지 않는다.
- A(`local-ai-performance-center`)를 바꾸면 B·C도 영향을 받는다(프로젝트 참조).
- 안전·데이터 경로(Operator·OperatorHost·Migration·ConsoleSignal, E의 Policy·Automation — 정본은 `.quality-gate/policy.json`의 `r2_paths`): 바꾸면 영향 테스트 선택이 항상 전체 회귀(FULL)이고 신중한 검토 대상.
- 테스트 수가 바뀌면 `docs/VERIFICATION.md`의 표도 갱신한다. 플랫폼별 기준선은 `.quality-gate/baseline.json`(Windows와 Linux 수를 직접 비교하지 않음).
