/* 자동 생성 파일 — 직접 수정 금지. 원본: config/iron_stage1_thresholds.json, config/mapping_rules.json, config/gates.json
 * 생성: python -I tools/build_iron_config.py */
(function (root) { root.IRON_CONFIG = {
 "thresholds": {
  "_provenance": {
   "note": "IRON Stage 1 (feat/iron-ui-stage1) 소스에서 tools/extract_stage1_thresholds.py로 추출한 UI 주의 기준. Stage 1은 값을 저장하지 않으므로 '실제 설정' = 소스의 기본값·허용 범위. 하드웨어(WireView 펌웨어) 보호 임계값과 무관.",
   "repository": "Heo1113/pc-control-center",
   "branch": "feat/iron-ui-stage1",
   "commit": "187d5339a2dda4bfdf811b6dc8d3ead5944878e0",
   "files": {
    "src/Iron.App/Presentation/ShellViewModel.cs": "34-35 (NumericSetting 기본값·범위)",
    "src/Iron.App/Presentation/Alerts.cs": "26 PinLatchReadings, 29 ApproachingShare, 43-48 IsHot/LevelOf (>= 비교)",
    "src/Iron.App/Presentation/DeviceViewModels.cs": "35 PinScaleA"
   },
   "sha256": {
    "src/Iron.App/Presentation/ShellViewModel.cs": "e527719b95fdbfdc860ab5934b06ee76dd927cf90105b5fff4df238c8846f1e3",
    "src/Iron.App/Presentation/Alerts.cs": "b7e923720ca7b9499ddcc5cb35bbbc0b832697fbb347d0df962bc229dfb962a4",
    "src/Iron.App/Presentation/DeviceViewModels.cs": "b1c936436248e237f4f4f3f22d37735b9d4d42c77260739297aca2f2154fee7b"
   }
  },
  "rules": {
   "gpuTemperature": "GPU 코어 온도(NVML 'GPU Temperature'에 해당) >= 기준이면 해당 GPU만 즉시 경고. 핫스팟·메모리 정션은 Stage 1 기준이 없으므로 표시만 하고 경고하지 않음.",
   "pinLevel": "핀 전류 >= 기준이면 Over(적색), >= 기준 x pinApproachingShare 이면 Approaching(앰버)",
   "pinLatch": "Over 상태가 서로 다른 HWiNFO 타임스탬프 기준으로 pinLatchReadings회 연속이면 '핀 불균형 주의' 래치",
   "independence": "WireView 데이터가 없거나(USB 해제·미연결·INCOMPLETE) 해제되면 핀 경고만 해제되고 GPU 온도 경고는 영향받지 않음"
  },
  "notDefinedInStage1": [
   "imbalancePercent (RC2의 35%는 Stage 1에 없는 값)",
   "connectorTemperatureC (RC2의 75 °C는 Stage 1에 없는 값)",
   "pinCriticalA (RC2의 9.0 A는 Stage 1 입력 범위 상한이지 경고 기준이 아님)"
  ],
  "gpuTemperatureC": {
   "default": 72.0,
   "min": 55.0,
   "max": 95.0,
   "decimals": 0
  },
  "wireViewPinCurrentA": {
   "default": 7.0,
   "min": 4.0,
   "max": 9.0,
   "decimals": 1
  },
  "pinApproachingShare": 0.72,
  "pinLatchReadings": 3,
  "pinScaleMaxA": 9.5
 },
 "rules": {
  "version": 1,
  "_note": "HWiNFO read/sdb 리딩을 IRON 항목에 대응시키는 규칙. 이름(정규식)은 후보를 고르는 데만 쓰고, 채택은 SDB 'Unit'(정규화)이 허용 단위와 맞을 때만 한다. 실제 이름은 사용자 PC의 인벤토리(sdb_dump.json)로 확정해야 하며, 확정 전에는 후보·거부 사유를 모두 보고한다. 정규식은 JavaScript와 .NET에서 같은 뜻이 되는 문법만 사용한다. HWiNFO REST에는 언어와 무관한 센서·리딩 식별자가 없습니다(공식 명세: 이름과 type 키로 찾음, read에는 이름·type 키·Value만). 그래서 read 이름이 SDB에 없으면 readingAliases(실측으로 확인한 현지화 이름)로만 같은 센서·같은 type 키의 SDB 리딩에 결합하고, 단위는 그 SDB 리딩으로 검사합니다.",
  "units": {
   "°C": [
    "°C",
    "℃",
    "C",
    "degC"
   ],
   "°F": [
    "°F",
    "F"
   ],
   "W": [
    "W"
   ],
   "A": [
    "A"
   ],
   "V": [
    "V"
   ],
   "%": [
    "%"
   ],
   "MHz": [
    "MHz"
   ],
   "MB": [
    "MB",
    "MiB"
   ],
   "GB": [
    "GB",
    "GiB"
   ],
   "RPM": [
    "RPM"
   ]
  },
  "readingAliases": {
   "_note": "SDB 이름(영어) → 실측에서 확인한 read 이름. 출처: HWiNFO 8.61-6135 Beta 한국어, 2026-12-05 실측 30초 대조(Ryzen 7 9800X3D, NVMe 2개). 확인되지 않은 번역은 넣지 않습니다(없으면 N/A).",
   "CPU Package Power": [
    "CPU 패키지 전력 소비"
   ],
   "Drive Temperature": [
    "디스크 온도"
   ],
   "Drive Temperature 2": [
    "디스크 온도 2"
   ],
   "Drive Temperature 3": [
    "디스크 온도 3"
   ]
  },
  "typeCheck": {
   "_note": "센서별 허용 type 키(readings.*.types)를 정확 이름·별칭 결합 모두에 같이 적용합니다. 근거: 공식 HWiNFO_REST_API_SKILL.md(malikm/HWiNFO@97f5d5d)의 type 키 표(0 NONE, 1 TEMP, 2 VOLT, 3 FAN, 4 CURRENT, 5 POWER, 6 CLOCK, 7 USAGE, 8 OTHER — type은 항상 트리 단계이며 Value만 담음)와 SDB tReadingType.eType(같은 0..8 이름), 실측(12-05·12-07 6135 한국어: Tctl 1/eType 1/°C, CPU 패키지 전력 5/5/W, 디스크 온도 1/1/°C), 기존 픽스처(모두 같은 type). 판정: read type 키가 없으면 TYPE_MISSING, 허용 목록 밖이면 TYPE_MISMATCH, SDB eType이 있으나 0 이상 정수가 아니면(문자열·소수·null 등) TYPE_INVALID, 정수인데 type 키와 다르면 TYPE_MISMATCH, 단위가 규칙과 다르면 UNIT_MISMATCH — 모두 N/A. eType이 없으면(tReadingType 또는 eType 키 없음) 명세상 필수인 type 키로 판정하고 사유에 '호환'을 남깁니다: 명세는 eType의 생략 여부를 말하지 않고, type 키가 같은 분류를 이미 담기 때문입니다(실측 응답은 모두 eType을 냈으므로 실측 통과는 이 허용에 기대지 않음). typeUnits는 type 이름에 맞는 단위 표(명세는 type과 단위의 관계를 정하지 않으므로 IRON 규칙)이며, types가 있는 규칙의 단위가 이 표를 벗어나면 설정 검사(checkRules)가 실패합니다. types는 실측 근거가 있는 세 값에만 둡니다(그 밖의 규칙은 기존과 같음).",
   "typeUnits": {
    "1": [
     "°C",
     "°F"
    ],
    "2": [
     "V"
    ],
    "3": [
     "RPM"
    ],
    "4": [
     "A"
    ],
    "5": [
     "W"
    ],
    "6": [
     "MHz"
    ],
    "7": [
     "%"
    ]
   }
  },
  "groups": {
   "cpu": {
    "sensor": "^CPU \\[#(\\d+)\\]",
    "readings": {
     "tctl": {
      "name": "^(CPU \\()?Tctl/Tdie\\)?$",
      "types": [
       "1"
      ],
      "units": [
       "°C"
      ]
     },
     "packagePower": {
      "name": "^(CPU Package Power|Package Power)$",
      "types": [
       "5"
      ],
      "units": [
       "W"
      ],
      "_note": "CPU PPT는 별도 채널(패키지 전력 추적 한도 기준 값)이라 패키지 전력으로 대신하지 않습니다."
     },
     "usage": {
      "name": "^Total CPU Usage$",
      "units": [
       "%"
      ]
     }
    },
    "_note": "같은 물리 CPU([#n] 번호가 같은 그룹, 예: 기본 그룹과 ': Enhanced' 그룹)는 합쳐서 찾고, 가장 작은 번호의 CPU만 씁니다. 다른 소켓 값은 섞지 않습니다. 같은 이름의 리딩이 그룹마다 다른 값이면 모호해서 N/A."
   },
   "gpu": {
    "sensor": "^GPU \\[#(\\d+)\\]",
    "readings": {
     "coreTemp": {
      "name": "^GPU Temperature$",
      "units": [
       "°C"
      ]
     },
     "hotspotTemp": {
      "name": "^GPU Hot ?Spot Temperature$|^GPU Hot ?Spot$",
      "units": [
       "°C"
      ]
     },
     "memJunctionTemp": {
      "name": "^GPU Memory Junction Temperature$",
      "units": [
       "°C"
      ]
     },
     "power": {
      "name": "^(GPU Power|Total Board Power|GPU Power \\(Total\\))$",
      "units": [
       "W"
      ]
     },
     "load": {
      "name": "^(GPU Core Load|GPU Utilization)$",
      "units": [
       "%"
      ]
     },
     "vramUsed": {
      "name": "^(GPU Memory Allocated|GPU Memory Used|GPU D3D Memory Dedicated)$",
      "units": [
       "MB",
       "GB"
      ]
     },
     "clock": {
      "name": "^GPU Clock$",
      "units": [
       "MHz"
      ]
     }
    }
   },
   "ram": {
    "sensor": "^System:",
    "readings": {
     "usedMB": {
      "name": "^Physical Memory Used$",
      "units": [
       "MB",
       "GB"
      ]
     },
     "availableMB": {
      "name": "^Physical Memory Available$",
      "units": [
       "MB",
       "GB"
      ]
     },
     "loadPct": {
      "name": "^Physical Memory Load$",
      "units": [
       "%"
      ]
     }
    }
   },
   "dimm": {
    "sensor": "DIMM|SPD|DDR5",
    "readings": {
     "temp": {
      "name": "Temperature|^DIMM",
      "units": [
       "°C"
      ]
     }
    }
   },
   "nvme": {
    "sensor": "^S\\.M\\.A\\.R\\.T\\.:",
    "readings": {
     "temp": {
      "name": "^Drive Temperature$|^Temperature$",
      "types": [
       "1"
      ],
      "units": [
       "°C"
      ],
      "_note": "기본 온도만. 'Drive Temperature 2/3'(보조 센서)은 최대 기본 온도에 넣지 않습니다."
     },
     "remainingLife": {
      "name": "Remaining Life",
      "units": [
       "%"
      ]
     }
    },
    "_note": "드라이브 그룹(S.M.A.R.T.)은 이름만으로 NVMe로 세지 않습니다. Windows 물리 디스크 목록(번호·모델·일련번호·STORAGE_BUS_TYPE·드라이브 문자)과 그룹 이름의 일련번호(괄호, 정확히 같을 때)·드라이브 문자(모든 문자를 가진 디스크가 하나이고 모델명도 같을 때 — Windows 이름이 잘린 경우에만 12자 이상 앞부분 일치 인정)·모델명(같은 모델 디스크가 하나일 때) 순서로 맞추고, 그 디스크의 버스가 NVMe(17)일 때만 최대 기본 온도에 넣습니다. 모델명에 'NVMe'가 있는지는 보지 않습니다. 대응이 모호하거나 목록이 없거나 버스가 USB·RAID·SCSI·Unknown이면 NVMe로 세지 않고 사유를 남깁니다(BUS_UNCONFIRMED). SATA 등 확실히 다른 버스는 NOT_NVME."
   },
   "wireview": {
    "sensor": "WireView",
    "pinName": "(?:Pin|12V)\\s*#?\\s*([1-6])(?![0-9])",
    "pinUnits": {
     "currentA": [
      "A"
     ],
     "voltageV": [
      "V"
     ],
     "powerW": [
      "W"
     ]
    },
    "totalPower": {
     "name": "^(Total Power|Power Total|Connector Power)$",
     "units": [
      "W"
     ]
    },
    "temperature": {
     "name": "Temp",
     "units": [
      "°C"
     ]
    }
   }
  }
 },
 "gates": {
  "version": 1,
  "_note": "G1~G5 판정 기준의 단일 출처. poc/Collect-HWiNfoRest.ps1, poc/HWiNfoRestPoC (analyze), 문서가 모두 이 파일의 값을 사용한다. 단기 게이트 PASS는 LIVE_CAPTURE 데이터로만 가능하며, OFFLINE_JSON·SYNTHETIC 데이터로는 항상 UNVERIFIED.",
  "ports": {
   "basalt": 8080,
   "hwinfo": 8764,
   "relay": 8765,
   "forbidden": [
    8080
   ]
  },
  "hwinfo": {
   "expectedUpdateMs": 2000,
   "minPollMs": 500,
   "_source": "공식 HWiNFO_REST_API_SKILL.md (malikm/HWiNFO@97f5d5d): readings update at the sensor source's own rate (about every 2 s)"
  },
  "freshness": {
   "maxAgeMs": 6000,
   "maxFrozenMs": 6000,
   "_rule": "age = (수신 시각 + ping 시계 오프셋) - 'Timestamp ms'. 'Timestamp ms'가 maxFrozenMs 동안 증가하지 않거나 age > maxAgeMs 이면 STALE. RS <= Timestamp <= RE 위반 또는 역행은 INVALID(폐기)."
  },
  "G1": {
   "name": "API 연결·지연·신선도·오버헤드",
   "samples": 60,
   "intervalMs": 1000,
   "successRatePctMin": 100,
   "versionRequired": 1,
   "rttP95MsMax": 300,
   "readoutP95MsMax": 250,
   "timestampViolationsMax": 0,
   "staleSamplesMax": 0,
   "hwinfoCpuOverheadPctMax": 3.0,
   "_overhead": "REST 서버를 끈 기준선(Baseline 모드)과 REST 폴링 중(Collect 모드)의 HWiNFO64 CPU 사용률 차이. 기준선이 없으면 G1은 UNVERIFIED."
  },
  "G2": {
   "name": "SDB↔Read 매핑·단위 기반 센서 식별",
   "readToSdbMappingPctMin": 99.0,
   "unitMismatchesMax": 0,
   "decimalCommaSuspectsMax": 0,
   "expectedGpuCount": 2,
   "requiredCpu": [
    "tctl",
    "usage"
   ],
   "requiredPerGpu": [
    "coreTemp",
    "power",
    "load"
   ],
   "requiredRam": [
    "usedMB"
   ],
   "informational": [
    "cpu.packagePower",
    "gpu.hotspotTemp",
    "gpu.memJunctionTemp",
    "gpu.vramUsed",
    "dimm.temp",
    "nvme.temp",
    "nvme.remainingLife"
   ],
   "_decimalComma": "공식 문서는 Value 문자열의 쉼표를 지우라고만 한다. 소수점이 쉼표인 로캘이면 '64,8'이 648이 되므로, 쉼표 뒤 숫자가 1~2자리로 끝나는 값(천 단위 구분은 항상 3자리)을 의심 값으로 세어 1건이라도 있으면 G2 미달."
  },
  "G3A": {
   "name": "WireView Pro II 단독 접근 (HWiNFO만 접근)",
   "samples": 600,
   "intervalMs": 1000,
   "pinsRequired": 6,
   "frozenDistinctTimestampsMax": 10,
   "dropSamplesMax": 0,
   "requiresOperatorAttestation": true,
   "_rule": "6핀 전류(A) 모두 매 샘플에 존재해야 함(INCOMPLETE 0). WireView 센서의 모든 수치가 서로 다른 HWiNFO 타임스탬프 기준 frozenDistinctTimestampsMax회 넘게 같으면 FROZEN. 소유권은 REST 센서 노출만으로 확정하지 않으며 운영자 확인과 증거(프로세스·PnP)를 함께 기록한다."
  },
  "G3B": {
   "name": "WireView 동시 접근",
   "status": "NOT_RUN",
   "_rule": "사용자 별도 승인 전 실행 금지"
  },
  "G4S": {
   "name": "운용성 단기 확인 (수동 기록)",
   "checks": [
    "HWiNFO 재실행 후 REST 서버 자동 시작 여부 기록",
    "8764/8765 점유 시 기존 프로세스 무변경 중단(Exit 1)"
   ]
  },
  "G5": {
   "name": "Relay·Remote 자동 부정 테스트",
   "command": "python -m unittest discover -s tests -p \"test_*.py\" -v",
   "lanExposure": "NOT_RUN (--allow-lan 은 별도 승인 전 금지)"
  },
  "evidence": {
   "_note": "소유권·동시 접근 증거 수집용. 프로세스 이름은 추정이며 Inventory 결과로 사용자 PC의 실제 이름을 확인해 고쳐야 한다. 수집기는 어떤 프로세스도 종료하지 않는다.",
   "hwinfoProcessNames": [
    "HWiNFO64",
    "HWiNFO32",
    "HWiNFO"
   ],
   "wireViewClientProcessNames": [
    "WireView",
    "WireView2",
    "WireView2-SW",
    "WireViewPro2",
    "WireViewPro",
    "iUnity"
   ],
   "scanPattern": "wire|unity|iron|pccontrol|basalt|hwinfo",
   "usbIds": {
    "wireViewPro2": {
     "pnp": "VID_0483&PID_5740",
     "_source": "CLAUDE_CODE_IMPLEMENTATION_PROMPT.md (A-Slim) — STM32 USB CDC, EF05/EF06"
    },
    "antecFluxPro": {
     "pnp": "VID_2022&PID_0522",
     "_source": "CLAUDE_CODE_IMPLEMENTATION_PROMPT.md (A-Slim) — 12바이트 HID"
    }
   }
  },
  "exitCodes": {
   "0": "수집 완료 · G1 PASS (Inventory/Baseline은 정상 완료)",
   "1": "정책 위반·포트 상태 불일치 — 기존 프로세스 무변경 중단",
   "2": "연결·버전 실패",
   "3": "수집 완료 · G1 FAIL(기준 미달)",
   "4": "수집 완료 · G1 UNVERIFIED(기준선 없음·출처 미확인·합성)",
   "5": "WireView 동시 접근 위험 감지 — 수집 중단(프로세스는 건드리지 않음)"
  }
 }
}; })(typeof self !== 'undefined' ? self : this);
