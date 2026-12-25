# IMCCombatAI

Receives drone orders from [IMCSender](../IMCSender/README.md), navigates and hands off to vanilla combat AI. Navigation requires a same-grid remote control, AI Flight and AI Offensive block; Override also requires gyros and forward/braking thrusters. Configure vanilla targeting in the AI blocks.

## Commands

- `aim auto` — cancel navigation, disable AI behavior and automatically select and track hostile grids. Save `AimOnStartup=true` to resume after a reboot, recompile or `reload`.
- `aim sethome` — save the remote’s current forward direction in PB CustomData. Existing three-component headings remain readable. During `aim auto`, the ship returns to this heading whenever focus is absent.
- `aim clearhome` — remove the saved heading and cancel any return.
- `aim on` — track focus for this session only, ignoring the saved heading. Clear automatic startup.
- `aim off` — release aiming gyros and return to idle.
- `stop` — cancel orders, release overrides and enable dampeners.
- `weapons on|off` — toggle cached weapons and autofire; combat orders enable weapons.
- `reload` — cancel the current task, discard queued navigation orders, refresh settings and blocks, clear all same-grid gyro overrides and resume automatic aiming if enabled, otherwise enter idle.
- `status` — display current task.

IGC accepts the stop and weapon strings above, and MyTuple<Vector3D, double, bool> (world target, radius in meters, combat flag) or MyTuple<Vector3D, double, bool, Vector3D> (additional world-space approach offset inside radius). Hold brakes and stops; combat hands off at radius.

## Standalone aiming

Align one same-grid remote with the fixed guns. Fit working gyros on a mobile grid and install WeaponCore. AI blocks and autofire groups are optional for aiming. On startup, after recompilation and on every `reload`, the script clears **all same-grid gyro overrides**, including those set by pilots or other scripts. Use `aim auto` for unattended operation. Any accepted navigation order, `aim off` or `stop` clears automatic startup, even if the ship is already at its destination. With `aim on`, select your own WeaponCore focus. Tracking and return use every tick. While waiting, the script checks every 10 ticks.

In `aim auto`, the script checks WeaponCore contacts every 10 ticks and selects in this order:

1. Keep the current focus if WeaponCore lists it as an enemy grid. A lost contact gets 0.5 seconds to return, with firing suspended.
2. Use a strict majority of working same-grid WeaponCore turrets targeting valid enemy grids. Each turret votes once. Turrets without a valid target abstain.
3. Otherwise choose the enemy grid with the highest positive WeaponCore threat score.

Turret voting runs only during acquisition, up to 16 weapon parts per pass. With no candidate the ship waits or returns home. The return leaves roll free, releases gyros within 0.25° and restarts beyond 0.5°. After initialization, aiming skips existing gyro overrides. Pilot translation and roll remain available. Use `FireWhileAimAuto=true` on a fixed weapon group to fire at the selected focus. Run `aim off` before disabling or recompiling the PB.

## PB CustomData

```ini
[IMCCombatAI]
; Remote uses vanilla autopilot; Override uses thrust/gyros in space, no obstacle avoidance.
FlightMode=Remote
; Resume standalone focus tracking after initialization.
AimOnStartup=false
; World azimuth and elevation in degrees, up to 3 decimals. Blank disables return.
AimHome=
; 0 for hitscan, otherwise projectile m/s assuming inherited ship velocity.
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
Aim=
; Trigger when accepted navigation order changes or is cancelled.
CommandChanged=

[IMCCombatAI.AutoFire.1]
; Optional WeaponCore group; blank disables. Add numbered sections for more groups.
WeaponGroup=
; Also fire in aim auto at a confirmed hostile grid.
FireWhileAimAuto=false
; Salvo interval in seconds.
PeriodSeconds=15
; Minimum and maximum range in meters; 0 max uses weapon range.
MinRange=1000
MaxRange=0
```

In vanilla combat, autofire requires a matching hostile weapon target and WeaponCore focus. In `aim auto`, opted-in groups can fire at the confirmed hostile focus as soon as the remote points within 0.25° of the predicted aim direction. No separate gun lock or settling delay is required. Range and readiness still apply to each gun. `aim on` and returning home never trigger autofire. Use `weapons off` to inhibit firing. See [research notes](WeaponCore-VLS-Notes.md).
