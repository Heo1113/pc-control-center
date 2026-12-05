# e761afe re-audit reproductions — d5ff366 (before) vs fix/iron-stage2-reaudit (after)

pass = the defect is present. Linux, .NET 10, xUnit v3 (dotnet test --filter-method). Sources: Stage2ReauditRepro.cs.txt, AppReauditRepro.cs.txt

## before (d5ff366): 5/5 reproduced
```
R01_FrozenSensorsWithIntermittent503AreTakenAsNewMeasurements =>  total: 1  failed: 0  succeeded: 1 
R01_OneBackwardTimestampIsTakenAsARestart =>  total: 1  failed: 0  succeeded: 1 
R08_StartRacingDisposeLeavesReaderThreadsBehind =>  total: 1  failed: 0  succeeded: 1 
R02_MeasurementsOneThreeFiveConfirmThePinWarning =>  total: 1  failed: 0  succeeded: 1 
R05_RealModeAcceptsUsbReleasedAndTheTrayReleasesThePort =>  total: 1  failed: 0  succeeded: 1 
```

## after (this branch): 0/5 reproduced (each repro now fails)
```
R01_FrozenSensorsWithIntermittent503AreTakenAsNewMeasurements =>  total: 1  failed: 1  succeeded: 0 
R01_OneBackwardTimestampIsTakenAsARestart =>  Assert.Equal() Failure: Values differ  Expected: 4000  Actual: 500000  total: 1  failed: 1  succeeded: 0 
R08_StartRacingDisposeLeavesReaderThreadsBehind =>  total: 1  failed: 1  succeeded: 0 
R02_MeasurementsOneThreeFiveConfirmThePinWarning =>  Assert.Equal() Failure: Collections differ  Expected: [False, False, True]  Actual: [False, False, False]  total: 1  failed: 1  succeeded: 0 
R05_RealModeAcceptsUsbReleasedAndTheTrayReleasesThePort =>  Assert.Empty() Failure: Collection was not empty  total: 1  failed: 1  succeeded: 0 
R01_FrozenSensors...: "one frozen time counted as 1 measurements"
R08_StartRacingDispose...: "race not hit in 300 tries"
```

## IRON-11 (Linux, a process named WireView2 running, RC3 Collector tests)
```
before (d5ff366): test_collect_against_mock_server ... FAIL (the re-audit case: WireView in the synthetic SDB while a WireView client runs)
after:            test_collect_against_mock_server ... ok (synthetic SDB without WireView), test_wireview_client_running_blocks_collection ... ok (guard kept)
```

## IRON-12 (Linux publish of win-x64, report only: the history dependence did not reproduce on Linux)
```
d5ff366 script: fresh 7b28605e… / Release build + publish + tests first 7b28605e… / plain publish + tests first 7b28605e…
new script:     fresh 7070623a… / with history 7070623a… (zip 37df762a… both)
```
