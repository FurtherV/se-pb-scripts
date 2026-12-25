# IMCCombatAI

Receives drone orders from [IMCSender](../IMCSender/README.md), navigates and hands off to vanilla combat AI. Navigation requires a same-grid remote control, AI Flight and AI Offensive block; Override also requires gyros and forward/braking thrusters. Configure vanilla targeting in the AI blocks.

## Commands

- `guard` — defend the remote’s current position and forward heading. Repeat to reset both.
- `aim off` — cancel guard duty (compatibility alias for `stop` while guarding).
- `stop` — cancel orders, release overrides and enable dampeners.
- `weapons on|off` — toggle cached weapons and autofire; combat orders enable weapons.
- `reload` — cancel the current task, discard queued navigation orders, refresh settings and blocks, clear all same-grid gyro overrides and resume a saved guard order if enabled, otherwise enter idle.
- `status` — display current task.

IGC accepts the stop and weapon strings above, and MyTuple<Vector3D, double, bool> (world target, radius in meters, combat flag) or MyTuple<Vector3D, double, bool, Vector3D> (additional world-space approach offset inside radius). Hold brakes and stops; combat hands off at radius.

## Guard duty

Use one same-grid remote aligned with the guns, free gyros and WeaponCore. Guard disables vanilla AI behavior. Run `guard` locally or send MyTuple<Vector3D, double> (world anchor, arrival radius in meters). The ship travels using FlightMode, brakes and saves its arrival heading. It keeps the assigned coordinates as the anchor.

Beyond the larger of GuardReturnDistance and the arrival radius, the ship suspends aiming and script autofire. Direct thrust brings it inside half that threshold before braking and resuming defense. Provide thrust in all six directions on mobile ships. Return has no obstacle avoidance. Use open space and leave braking room.

The PB saves the order in CustomData (GuardActive, GuardPosition, GuardRadius and GuardForward). Reboots, recompiles and `reload` resume guard duty. Stop or another navigation order cancels it. Startup and reload clear all same-grid gyro overrides. Use [IMCAimbot](../IMCAimbot/README.md) separately for piloted aiming. Version 2 ignores legacy AimOnStartup and AimHome. Issue a new guard order after upgrading.

Guard checks WeaponCore contacts every 10 ticks in this order:

1. Keep the current focus if WeaponCore lists it as an enemy grid. A lost contact gets 0.5 seconds to return, with firing suspended.
2. Use a strict majority of working same-grid WeaponCore turrets targeting valid enemy grids. Each turret votes once. Turrets without a valid target abstain.
3. Otherwise choose the enemy grid with the highest positive WeaponCore threat score.

Turret voting runs only during acquisition, up to 16 weapon parts per pass. With no candidate the ship waits or returns home. The return leaves roll free, releases gyros within 0.25° and restarts beyond 0.5°. After initialization, aiming skips existing gyro overrides. Pilot translation and roll remain available. Use `FireWhileAimAuto=true` on a fixed weapon group to fire at the selected focus. Run `stop` before disabling or recompiling the PB.

## PB CustomData

The PB generates commented defaults with blank timer and weapon assignments.

```ini
[IMCCombatAI]
; Remote uses vanilla autopilot; Override uses thrust/gyros in space, no obstacle avoidance.
FlightMode=Override
; Start returning beyond this distance in meters or the order radius, whichever is larger.
GuardReturnDistance=100
; 0 for hitscan, otherwise inherited-velocity projectile speed in m/s.
ProjectileSpeed=0
; Positive m/s; Remote is limited by autopilot.
SpeedLimit=500
; Remote autopilot collision avoidance.
CollisionAvoidance=true
; IGC channel; match sender.
IGCTag=IMCCombatAI
; 0 accepts any sender; otherwise exact IGC address.
AllowedSender=0
; Enable beacon task reporting; blank name selects sole same-grid beacon.
BeaconStatus=false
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
Guard=
Return=
; Trigger when accepted navigation order changes or is cancelled.
CommandChanged=

[IMCCombatAI.AutoFire.1]
; Optional WeaponCore group; blank disables. Add numbered sections for more groups.
WeaponGroup=
; Also fire in guard mode at a confirmed hostile grid.
FireWhileAimAuto=false
; Salvo interval in seconds.
PeriodSeconds=15
; Minimum and maximum range in meters; 0 max uses weapon range.
MinRange=1000
MaxRange=0
```

In vanilla combat, autofire requires a matching hostile weapon target and WeaponCore focus. In guard mode, opted-in groups can fire at the confirmed hostile focus as soon as the remote points within 0.25° of the predicted aim direction. No separate gun lock or settling delay is required. Range and readiness still apply to each gun. Returning to station suspends autofire. Use `weapons off` to inhibit firing.
