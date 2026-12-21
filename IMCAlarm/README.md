# IMCAlarm

Triggers timers when same-grid WeaponCore turrets acquire or lose their last hostile target. Requires WeaponCore. Alarm state persists across recompiles.

## Commands

- `reload` — reload settings and rediscover blocks.
- `status` — report alarm state.

## PB CustomData

```ini
[IMCAlarm]
; Exact timer names on PB grid; blank disables output.
EnemyDetected=
EnemyNoLongerDetected=
; Optional exact LCD name, displays status and last 12 events.
LCD=
```

Settings refresh every 1000 game ticks. Scans check up to 24 weapon parts every 100 ticks.
