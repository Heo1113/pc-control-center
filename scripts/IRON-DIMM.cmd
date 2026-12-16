@echo off
setlocal
start "" "%~dp0Iron.App.exe" --source real --layout viewer --settings-dir "%~dp0viewer-settings" --cpu-pawnio --ram-pawnio 4 --external-devices off --hwinfo-url off
endlocal
