# IRON 실측 데이터 사용법

IRON은 기본으로 **실제 센서 값**으로 켜집니다(`Iron.App.exe`만 실행). 모의 데이터는 개발용 옵션(`--source mock`, `--mock-state`, `--mock-gpus`, `--render-screens`, `--smoke-test`)을 줄 때만 쓰며, 그때는 제목 표시줄에 `모의 데이터` 배지가 붙습니다. 알 수 없는 값은 지어내지 않고 `N/A`로 표시합니다.

```powershell
.\Iron.App.exe
```

설정은 `%LOCALAPPDATA%\IRON\settings.json`에 저장됩니다(`--settings-dir DIR`로 바꿀 수 있음). WireView·FLUX PRO 같은 외부 장치는 기본으로 숨겨져 있고, 설정 › 외부 장치에서 켭니다(`--external-devices on|off`로 이번 실행만 바꿀 수 있음).

일반 사용자 권한으로 동작합니다(관리자 권한·드라이버 설치 없음).

## 값이 어디서 오나

| 화면 | 출처 | 없을 때 |
|---|---|---|
| GPU 온도·전력·사용률·VRAM·클럭 | NVIDIA 드라이버(NVML) | GPU 카드에 "—", 상태 "미연결" |
| CPU 사용률, RAM | Windows | "—" |
| 프로세스별 GPU 메모리·엔진 | Windows GPU 성능 카운터(WDDM) | 목록이 비고 이유가 표시됨 |
| CPU Tctl·패키지 전력, NVMe 온도, WireView 6핀·전력 | HWiNFO의 REST 서버(127.0.0.1:8764) | "—" (HWiNFO 없이도 나머지는 동작) |

- 제목 표시줄의 "실측 데이터" 버튼에 마우스를 올리면 소스별 상태가 나옵니다: 실측 / 일부 실측 / 값 지연(표시 안 함) / 미연결 / 합성 시험 데이터.
- **값 지연**: 센서가 3주기 넘게 새 값을 주지 않거나, HWiNFO가 HTTP로는 답하지만 측정 시각이 6초 넘게 그대로이면 그 값은 화면에서 지웁니다. 오래된 값을 현재 값처럼 보여 주지 않습니다.
- **용량**: VRAM·RAM 총량을 읽지 못하면 "N/A"로 표시합니다(가정한 용량을 쓰지 않음). 단위는 Windows 작업 관리자와 같은 1024 단위입니다.

## HWiNFO 설정

1. HWiNFO를 센서 모드로 켭니다.
2. 설정에서 REST 서버를 켜고 주소를 `127.0.0.1`, 포트를 `8764`로 둡니다(LAN 공개는 쓰지 않음, 8080은 사용 금지).
3. IRON은 이 주소의 `/api/sensors/sdb`, `/api/sensors/read`만 읽습니다. 리디렉션·프록시를 따르지 않고 다른 주소로 접속하지 않습니다.

## 지금 하지 않는 것

- **WireView Pro II 직접 USB 통신**: 구현되지 않았습니다. IRON은 WireView의 COM 포트를 열지 않고 HWiNFO를 통해서만 읽습니다. 그래서 실측 모드에서는 "Release USB" 버튼·F9·트레이 메뉴가 꺼져 있고, 장치 화면의 펌웨어는 "확인 안 됨", 포트 소유는 "IRON은 COM 포트를 열지 않음 — HWiNFO가 읽음 (소유 프로그램 확인 안 됨)"으로 표시합니다(펌웨어 버전·포트 소유자를 확인한 사실처럼 쓰지 않음).
- **모의 전용 옵션**: `--usb-released`, `--mock-state`, `--mock-gpus`는 모의 화면에서만 씁니다. `--source real`·`--probe-real`과 함께 주면 오류로 거부합니다(창 없는 실행은 결과 폴더의 `options-error.txt`와 종료 코드 2).
- **Antec FLUX PRO 표시 송신**: 지원하지 않습니다(별도 개발 단계). 화면에는 USB 장치가 Windows에 보이는지만 표시합니다.
- **iUnity 감지·충돌 보호**: 별도 개발 단계입니다.
- **설정 저장**: 아직 저장하지 않습니다. IRON을 끄면 기본값으로 돌아갑니다.
- **NVML − WireView 차이**: WireView가 어느 GPU에 연결됐는지 IRON이 알 수 없어 계산하지 않습니다("연결 GPU 미확인").

## 두 GPU를 함께 쓰는 프로세스

- "전체"에서는 프로세스당 한 행이며, 전용 메모리가 가장 큰 GPU의 값입니다. 다른 GPU 사용량은 GPU·전용 메모리 칸의 툴팁에 나오고, 표시 값이 모든 GPU의 합계가 아니라는 점도 함께 적혀 있습니다.
- GPU 필터를 고르면 그 GPU에 메모리가 있는 프로세스가 모두 나오고, 값도 그 GPU의 것입니다.

## 패키지 확인

`Iron.App.exe.sha256`과 `BUILD-INFO.txt`에 해시, 커밋, 빌드한 .NET SDK가 적혀 있습니다. 같은 커밋을 같은 SDK로 빌드하면 같은 파일이 나옵니다.
