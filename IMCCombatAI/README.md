# IMCCombatAI

Receives drone orders from [IMCSender](../IMCSender/README.md), navigates and hands off to vanilla combat AI. Requires a same-grid remote control, AI Flight and AI Offensive block; Override also requires gyros and forward/braking thrusters. Configure vanilla targeting in the AI blocks.

## Commands

- `stop` — cancel orders, release overrides and enable dampeners.
- `weapons on|off` — toggle cached weapons and autofire; combat orders enable weapons.
- `reload` — refresh settings and blocks while idle, holding or faulted.
- `status` — display current task.

IGC accepts the stop and weapon strings above, and MyTuple<Vector3D, double, bool> (world target, radius in meters, combat flag) or MyTuple<Vector3D, double, bool, Vector3D> (additional world-space approach offset inside radius). Hold brakes and stops; combat hands off at radius.

## PB CustomData

```ini
[IMCCombatAI]
; Remote uses vanilla autopilot; Override uses thrust/gyros in space, no obstacle avoidance.
FlightMode=Remote
; Positive m/s; Remote is limited by autopilot.
SpeedLimit=500
; Remote autopilot collision avoidance.
CollisionAvoidance=true
; IGC channel; match sender.
IGCTag=IMCCombatAI
; 0 accepts any sender; otherwise exact IGC address.
AllowedSender=0
; Enable beacon task reporting; blank name selects sole same-grid beacon.
BeaconStatus=true
BeaconName=
; Optional prefix for beacon HUD status, followed by a space.
BeaconPrefix=
; Generated read-only IGC address.
Address=0

[IMCCombatAI.Callbacks]
; Exact same-grid timer names; blank disables. Trigger once on state entry.
Idle=
Transit=
Braking=
Holding=
Combat=
Fault=
; Trigger when accepted navigation order changes or is cancelled.
CommandChanged=

[IMCCombatAI.AutoFire.1]
; Optional WeaponCore group; blank disables. Add numbered sections for more groups.
WeaponGroup=
; Salvo interval in seconds.
PeriodSeconds=15
; Minimum and maximum range in meters; 0 max uses weapon range.
MinRange=1000
MaxRange=0
```

Autofire requires matching hostile acquired targets and WeaponCore focus during combat. See [research notes](WeaponCore-VLS-Notes.md).
