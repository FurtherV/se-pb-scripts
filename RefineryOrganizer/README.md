# RefineryOrganizer

Balances enabled ores across compatible same-grid refineries, prioritizing low ingot stocks. Tag refineries and cargo as configured; remove ingots separately.

## Commands

- reset — reload configuration and clear failures.
- cleanup — return input ore to cargo, disable refineries and PB.
- config — restore defaults and disable all ores; preserve ingot targets and mappings.
- discover — discover vanilla/modded ores and ingots, replace catalog and restore defaults. Requires suitable accessible inventories.

## PB CustomData

```ini
; Block selection and timing.
[RefineryOrganizer]
; Refinery name tag.
RefineryTag=[Refinery]
; Ore cargo name tag.
OreContainerTag=[Ore]
; Ingot cargo name tag.
IngotContainerTag=[Ingot]
; Optional exact LCD name.
LCDName=
; World refinery speed multiplier.
RefinerySpeedMultiplier=1
; Seconds between cycles.
IdleRuns=5
; Failures before stopping.
MaxConsecutiveFailures=3

; Ores: 0=off; positive=on.
[Ores]
Stone=0
Scrap=0
Iron=0
Gold=0
Magnesium=0
Silicon=0
Nickel=0
Silver=0
Cobalt=0
Platinum=0
Uranium=0

; Priority stock kg; 0=unranked.
[IngotTargets]
Iron=0
Gold=0
Magnesium=0
Silicon=0
Nickel=0
Silver=0
Cobalt=0
Platinum=0
Uranium=0

; Ore-to-ingot subtype names.
[OreIngotMap]
; Ore/Iron -> Ingot/Iron.
Iron=Iron

```

Set enabled ores to positive values. Stone and Scrap take priority; remaining positive targets rank by stock/target ratio. Targets do not stop processing. Add modded subtype names as needed.

## Refinery CustomData

```ini
[RefineryOrganizer]
; Final productivity percentage including upgrades; defaults to 100.
Speed=100
```

Optional ETA LCD uses vanilla recipe durations, configured world multiplier and refinery productivity. Run reset after changes.

