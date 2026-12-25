# IMCTorpedo

Run `launch auto safe` (alias `launch auto`) or `launch 123456789` with a hostile grid ID. Use `launch auto unsafe` to run the launch timer and delays without waiting for contact. The torpedo holds its initial heading until it finds a hostile grid. Distance actions wait for a target. After lock, normal contact loss rules apply. Auto prefers hostile focus then highest positive WeaponCore threat. Install a working WeaponCore block, one forward-facing controller, free gyros and forward thrust on the torpedo grid. Use a separate grid from the carrier. Disable dampeners for coasting. External commands execute next tick. Latest wins, with `abort` taking priority. Abort clears flight overrides and pending events. Already triggered timers and enabled emitters operate independently. Abort before recompiling.

On first scheduled run, the script adds this template if the [IMCTorpedo] section is missing. Existing settings are preserved.

```ini
[IMCTorpedo]
; launch auto safe waits for a target before starting the delay.
; launch auto unsafe starts the delay even without a target.
; Seconds to wait before triggering the launch timer.
BeforeLaunchSeconds=0

; Exact timer name without quotes. Leave blank to skip Trigger Now.
LaunchTimer=

; Seconds after the timer step before steering and thrust begin.
AfterLaunchSeconds=0

; Include this tag in each warhead or Prototech Microwave Emitter name.
; Detonate fires tagged warheads and discharges tagged emitters on this grid.
PayloadTag=[IMCTorpedo]

; Zero disables the deadman switch. Set e.g. 30 for a 30 m/s vector change
; in one flight tick, including a stop or bounce. Uses the tagged payload.
DeadmanDeltaMps=0
; Minimum speed before the change, in m/s.
DeadmanArmMps=50

; Blank or wait releases controls until the same target returns.
; Optional command once per loss, e.g. trigger "Lost Timer" or run "Flight PB" stop.
OnTargetLost=wait

; Remove the leading semicolons from all three lines of each desired action.
; Use up to 32 numbered sections. Each fires once per launch at or below
; the distance in meters from this PB to the target center, largest range first.
; Quote block names containing spaces. Text after the PB name is passed as arguments.
; [Action 1]
; DistanceMeters=500
; Action=trigger "Cluster Timer"

; [Action 2]
; DistanceMeters=100
; Action=detonate

; [Action 3]
; DistanceMeters=800
; Action=run "Shield PB" shields on
```

Use unique exact names. Leave LaunchTimer blank for immediate separation by external means. OnTargetLost also accepts trigger or run once per outage. Acquisition waits for contact. After launch each event runs once inside its PB-to-target-center range, largest first, one per tick. Equal distances follow file order. Use up to 32 sections numbered 0–9999.

For EMP only, remove the cluster event and put [IMCTorpedo] in the powered, fully charged Microwave Emitter’s name. Detonate calls Discharge on working tagged emitters and calls Detonate on tagged warheads. Configure shield timing on the release timer. Flight uses up to 16 gyros and 32 forward thrusters.

For shield impacts, add DeadmanDeltaMps=30 and DeadmanArmMps=50 under [IMCTorpedo]. Once guidance starts, a velocity vector change of at least 30 m/s from a previous speed of at least 50 m/s fires the tagged payload immediately, even during contact loss or unsafe flight without a lock. A sharp turn can also trigger it. The first detonate action consumes the switch. Abort takes priority.
