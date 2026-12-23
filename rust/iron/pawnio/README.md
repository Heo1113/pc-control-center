# PawnIO modules

`AMDFamily17.bin` and `SmbusPIIX4.bin` are signed modules of the PawnIO.Modules 0.1.6 release
(https://github.com/namazso/PawnIO.Modules/releases/tag/0.1.6), licensed under the GNU LGPL 2.1 (`COPYING`).
They are byte for byte the ones LibreHardwareMonitorLib 0.9.6 embeds, the library the WPF IRON uses for
`--cpu-pawnio` and `--ram-pawnio`:

| File | SHA-256 |
|---|---|
| AMDFamily17.bin | 099dc01d6db97ea997fec4a461e191cc64b9d7ce47c9d2153c451c56c2adcf50 |
| SmbusPIIX4.bin | 3f8b44c93eb030d59fb68c6fdc6857c61313eab2b6aa0ed64595396d71bf3ea3 |

IRON in Rust embeds them unchanged (`src/pawnio.rs`) and hands them to the installed PawnIO driver. The driver
itself is not part of IRON; it has to be installed separately.
