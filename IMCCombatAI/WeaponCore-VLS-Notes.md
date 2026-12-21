# WeaponCore VLS firing research

## Context

IMCCombatAI receives target positions through IGC, navigates into the requested radius and hands flight control to the vanilla AI Flight and AI Offensive blocks. The station sender can obtain a WeaponCore locked-target position, but the current navigation protocol carries coordinates, an arrival radius and a combat flag. It does not carry the target's entity ID or explicitly fire weapons.

The Merlin uses fourteen ML-70 Longbow missile launchers in a vertical-launch configuration. During ordinary piloted flight, these launchers can be configured for Mouse Control. Selecting automatic aim and AI trigger does not reliably produce autonomous launches.

WeaponCore source inspected at `E:\SpaceEngineers-Projects\Mods\WeaponCore\Data\Scripts\CoreSystems`. Live weapon definition values below were inspected on the test Merlin via SE-MCP.

## Longbow definition and firing behavior

| Property | Verified value |
|---|---|
| Block subtype | `ARYXLongbowLauncher` |
| Weapon movement type | Fixed |
| Turret controller / turret attached | False / false |
| TrackTargets / TrackProjectile | False / false |
| HasGuidance / HasRequireTarget | True / true |
| SuppressFire / FocusOnly | False / false |
| Primary ammo | Sabre Missile |
| Guidance | Smart |
| RequiresTarget / SkipAimChecks | True / true |
| Minimum targeting range | 1,000 m |
| Maximum targeting range | 10,000 m |
| Weapon aiming cone | 1 degree |
| Launcher axis relative to AI Flight forward direction | 90 degrees on all fourteen launchers |

Other real Longbow smart missile ammunition definitions inspected also use a 10 km maximum trajectory and require a target. The internal Missile Frags ammunition is a separate unguided projectile definition.

WeaponCore distinguishes aim control from the trigger mode. Control Mode Auto permits automatic target acquisition. Trigger Mode AI enables the ordinary AI firing path; Mouse Control accepts player trigger input.

### Ordinary WeaponCore automatic firing

- Fixed smart missiles get `SkipAimChecks` from their smart guidance, fixed weapon movement type and lack of target slaving.
- Despite skipping normal weapon aim checks, acquisition of a fixed smart missile requires construct focus. `CheckAcquire` and `AcquireTarget` prevent ordinary non-focus target acquisition in this case.
- The ordinary `AiShooting` condition still relies on `TargetLock` for standard grid targets. The fixed, non-turret Longbow does not have the ordinary turret controller or turret attachment path that sets this flag. The special projectile and custom turret controller branches do not normally apply to this Merlin.
- A confirmed explicit firing request can set `ShootCount` and use the explicit firing path instead. The usual working-state, ammo, reload, heat, sequence, target and AI shooting restrictions still apply.
- Before executing a smart missile shot, WeaponCore can additionally run `SmartLos()`. This checks for obstructions from the same construct along the launch direction. It can stop a launcher whose muzzle is blocked.

Source references (relative to the CoreSystems directory):

- `Definitions/SerializedConfigs/AmmoConstants.cs:594` — `SkipAimChecks`.
- `Session/SessionUpdate.cs:775-841` — acquire queue, ordinary firing condition and final shoot gate.
- `Session/SessionUpdate.cs:1022-1106` — `CheckAcquire` and `ShootWeapons`.
- `Ai/AiTargeting.cs:149-239` — focus candidates and range checks.
- `EntityComp/Parts/Weapon/WeaponTracking.cs:512-565` — `SmartLos`.

## Vanilla AI integration

WeaponCore has a separate, existing integration with vanilla AI blocks. It is important to account for this path before concluding that fixed weapons cannot fire automatically.

`Ai.Constructs.CombatBlockUpdates()` runs on the server when both an active combat and flight block are present. It:

1. Obtains the enemy entity from the offensive block's search component.
2. Synchronizes the enemy's topmost parent entity, normally its grid, to WeaponCore's construct focus.
3. Issues explicit firing requests to appropriate fixed weapons.

The integration ignores components with turrets or scan-only weapons and distinguishes three fixed-weapon cases:

| Weapon type | Vanilla AI firing condition |
|---|---|
| Radio slave | Weapon has a target |
| Guided | Enemy exists, flight aiming position is within maximum targeting range, and enemy is within the weapon's aiming cone |
| Other fixed weapons | AI Flight forward direction is aligned with its desired aiming position (dot product at least 0.9999, approximately 0.81 degrees), an enemy exists, and the target is in range |

The unguided branch calculates weapon-specific lead and provides a position-type shoot request. These branches call `RequestShootSync` directly and can arm `ShootCount`, bypassing the ordinary autonomous turret-lock restriction.

For the Longbow, the guided-weapon branch checks a one-meter-radius target sphere against the launcher's one-degree aiming cone. The cone points along the actual launcher axis. All fourteen VLS launchers on the Merlin point 90 degrees away from AI Flight's forward direction. A ship facing its enemy therefore cannot normally satisfy the Longbow's launch alignment requirement, even though its homing ammunition could turn toward that target after launch.

Forward-facing guided torpedo launchers and fixed railguns can satisfy their respective conditions when the vanilla flight AI points the ship at the enemy. Individual Expanse weapon definitions were not inspected, so their exact configuration remains unverified.

Source references:

- `Ai/AiConstruct.cs:179-209` — synchronize vanilla target to focus and target-requiring weapon components.
- `Ai/AiConstruct.cs:428-503` — `CombatBlockUpdates`, particularly the guided firing branch at lines 478-484.
- `Session/SessionUpdate.cs:217-234` — execute combat block updates and refresh construct focus.
- `Support/MathFuncs.cs:37-54` — `TargetSphereInCone`.
- `Ai/AiTargeting.cs:43-44` — cone direction and origin.
- `EntityComp/Parts/Weapon/WeaponFields.cs:332-334` — cone angle from the weapon's configured aiming tolerance.
- `EntityComp/Parts/Weapon/WeaponTypes.cs:342-384, 512-548` — explicit shoot request and `ShootCount` preparation.

## Identifying the intended target

The vanilla PB API exposes the combat block's currently selected enemy:

```csharp
long? enemyId = combat.SearchEnemyComponent.FoundEnemyId;
```

For grid targets this normally identifies a particular enemy block selected by vanilla AI. It can be null when no enemy is acquired. The AI can also target other entity types. WeaponCore's vanilla integration takes that enemy's topmost parent and synchronizes its ID to construct focus, so the two IDs need not be numerically equal.

The PB WeaponCore API offers:

- `GetAiFocus(droneGridId, 0)` — get the construct focus, normally the enemy grid ID after vanilla AI synchronization.
- `GetWeaponTarget(launcher, weaponId)` — get the weapon's actual acquired target. The PB backend conceals targeted block identities by returning the parent entity ID, allowing comparison to the focused grid ID.
- `GetSortedThreats` / `GetSortedThreatsByID` — detailed target information from WeaponCore's threat database, including relationships.
- `SetAiFocus` / `SetWeaponTarget` — explicit focus and target acquisition requests.

### Friendly-target handling

`SetAiFocus` checks that the target and WeaponCore AI exist and that it is invoked on the server, but it does not check faction relationships. This explains why a scripted test could set a friendly Merlin as the station's focus while manual selection disallowed locking friendly ships.

**Do not use the relationship returned by `GetAiFocus` as proof of hostility.** Its PB backend calls `GetEntityInfo`, which hardcodes the relationship to `Enemies`. A friendly focus can therefore appear hostile in that result.

`GetWeaponTarget` instead calls `GetDetailedEntityInfo`, which takes the relationship from the construct's target database when available. It defaults to `NoOwnership` when no relationship information is available. The sorted-threat APIs use the same detailed information. Normal focus target acquisition also has relationship filters, but explicit API requests and vanilla target synchronization have their own paths.

For scripted firing, require a valid acquired target with relationship `MyRelationsBetweenPlayerAndBlock.Enemies`. Reject unknown, friendly, neutral, unowned, empty and mismatched targets.

Source references:

- `Api/ApiBackend.cs:1015-1029` — `SetAiFocus`.
- `Api/ApiBackend.cs:442-447, 543-589` — `GetAiFocus` and hardcoded relationship.
- `Api/ApiBackend.cs:423-430, 486-540` — `GetWeaponTarget` and detailed relationship handling.
- `Api/ApiBackend.cs:450-483` — parent entity ID concealment.
- `Api/ApiBackend.cs:593-621` — sorted-threat APIs.
- `Ai/AiTargeting.cs:119-121, 207-215` — acquisition relationship filters.

## IMCCombatAI VLS implementation

The receiver now supports numbered `IMCCombatAI.AutoFire.*` sections with a terminal block group name, period, minimum range and optional maximum range. It uses vanilla AI's selected enemy and synchronized WeaponCore focus, matching each weapon's actual target ID and hostile relationship before requesting a salvo. The sender's GPS-only message format is retained.

Keep vanilla combat AI in charge of maneuvering and target acquisition. Extend the PB to explicitly request shots from configured VLS weapons that cannot satisfy WeaponCore's vanilla AI aiming cone.

1. In Combat state, require a vanilla combat target and a nonempty WeaponCore construct focus.
2. Discover and cache the configured VLS launchers on the drone's own grid. Identify appropriate weapons explicitly rather than firing every WeaponCore weapon.
3. Validate the weapon's actual acquired target against the construct focus, including a positively verified hostile relationship. Refuse to fire if the target is missing, unconfirmed or mismatched.
4. Verify the configured minimum and maximum engagement ranges, ammunition/readiness and appropriate shot timing.
5. Request a bounded number of shots through the WeaponCore PB API. `FireWeaponOnce` is implemented as a burst request, so verify how burst settings interact with the desired missile salvo. Avoid an indefinite firing toggle unless its cancellation behavior is deliberately implemented.
6. Cancel scripted firing when combat ends, a new positioning order arrives, an emergency stop is received, or the target is no longer valid.
7. Optionally extend locked-target IGC orders to transmit the designated target's entity ID along with its position. This permits strict matching against the controller's intended ship even when vanilla combat AI chooses another hostile. The current GPS-only orders cannot establish that identity. Decide how to handle GPS-only combat and backward compatibility before changing the protocol.

Relevant API methods include `GetAiFocus`, `GetWeaponTarget`, `GetSortedThreats`, `SetAiFocus`, `SetWeaponTarget`, `GetMaxWeaponRange`, `IsWeaponReadyToFire`, `FireWeaponOnce` and `ToggleWeaponFire`. Note that `IsWeaponReadyToFire` is a readiness check; it does not validate target identity or relationship.

References: `Api/CoreSystemsPbApi.cs` and `Api/ApiBackend.cs:1133-1183`.

### Weapon sequencing and bursts

The PB firing methods use WeaponCore's normal shoot manager. Both `FireWeaponOnce` and `ToggleWeaponFire` pass through the same firing gate, which calls `SequenceReady` when a weapon has a nonzero Weapon Group ID and a Sequence ID other than -1. The group is sorted by sequence ID and advances after the current sequence's burst count and delay have been satisfied. Explicit requests also respect the configured burst count and delay in the shoot manager.

The live Merlin's fourteen Longbows all use Weapon Group ID 1, distinct Sequence IDs 1 through 14, Burst Count 1 and Burst Delay 15 game ticks (approximately a quarter-second at normal simulation speed). This configuration is intended to stagger missile launches. Preserve these settings in the future PB implementation and allow WeaponCore to schedule the actual sequence. A per-weapon readiness result does not itself confirm that the weapon's sequence is currently eligible to fire.

The inspected source returns false for a sequence containing multiple weapons with the same sequence ID. Test group sequencing with unique IDs, including behavior when a launcher is disabled, unloaded or reloading, before relying on a scripted salvo in combat. A successful firing request can remain pending until its sequence is eligible, so cancellation and target validity during queued shots also require testing.

References: `Session/SessionUpdate.cs:578, 830-841`, `EntityComp/Parts/Weapon/WeaponComp.cs:352-391`, `Ai/AiConstruct.cs:506-550`, `EntityComp/Parts/Weapon/WeaponTypes.cs:484-548`.

## Live implementation tests

Tested against the hostile Factorum Orthrus-class Assault Cruiser in the live test world with block damage disabled. The Merlin was sent from the station using the existing sender and a 1,500 m combat threshold. The local spectator camera was set to Follow mode on the Merlin.

- Both the default empty template and the configured Longbow group compiled and loaded successfully.
- WeaponCore focus and actual weapon target IDs matched the Orthrus, and the weapon targets reported Enemies.
- All fourteen Longbows launched missiles in two observed salvos. The sequence generally advanced every 16 game ticks. Movement and ammunition reloads can delay requests beyond the configured 15-second minimum.
- The receiver used Update100 between salvos and Update10 while requests were pending.
- Emergency stop during a live salvo cleared four remaining queued requests. No further Longbow launches were observed in the following 120 game ticks.
- A controlled test of the installed receiver's target predicate with substituted WeaponCore results rejected friendly, neutral, unowned and mismatched targets, and accepted a matching hostile target in range.
- An API probe established that sending Off directly after FireWeaponOnce increases the pending shot count instead of cancelling it. Sending On and Off consecutively in the same game tick cleared the pending shot count. The implementation uses this verified cancellation path.

Further testing should cover multi-drone scaling, different ammunition and reload characteristics, and an actual friendly target attempting to acquire the weapon focus. The receiver's relationship and ID checks remain mandatory before each salvo and while requests are pending.
