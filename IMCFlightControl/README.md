# IMCFlightControl

Guarded cruise, planetary coast, tunnel flight, assisted ascent and displacement recovery for a ship's main cockpit grid.

## Commands

- `cruise [direction]` — forward (default), backward, up, down, left or right; directional forms such as downward also work.
- `disarm` — end cruise, clear overrides and enable dampeners.
- `coast` — apply forward thrust at the cruise override while maintaining at least `DisplacementMeters` of surface clearance. Steer manually. Requires natural gravity, surface elevation, and sufficient lift and forward thrust. Use `stop` to exit.
- `tunnel` — hold the current cockpit attitude, stabilize, and advance at 5 m/s with gyro and thrust overrides. Requires an occupied main cockpit, working gyros and forward/braking thrust. Use `stop` to exit.
- `ascend` — assist ascent in natural gravity; steer manually.
- `stop` — cancel assist, enable thrusters and dampeners, clear overrides.
- `reload` — reload while idle.

## PB CustomData

```ini
[IMCFlightControl]
; Cruise braking elevation above surface, meters; positive.
ClearanceMeters=10000
; Displacement recovery threshold and minimum coast clearance, meters; positive.
DisplacementMeters=6000
; Positive override percentages, capped at 30 and 100 respectively.
CruiseOverridePercent=15
AscentOverridePercent=30

[IMCFlightControl.ThrusterFuel]
; Optional exact modded thruster subtype = ion, hydrogen or atmospheric.
ExampleThruster=ion

[IMCFlightControl.State]
; Script-managed position checkpoint. Leave existing value intact.
Checkpoint=
```

Cruise prefers electric propulsion, with hydrogen assistance as needed. Ascent restores opposing thrusters at gravity exit. Jump-drive jumps can trigger displacement recovery.
