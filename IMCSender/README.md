# IMCSender

Sends navigation, combat and weapon orders to [IMCCombatAI](../IMCCombatAI/README.md) over IGC. Requires WeaponCore for locked targets.

## Commands

Use any prefix: `broadcast`, `unicast address`, or `multicast fleet`. Append one of:

- `X Y Z radius hold|combat|guard` — world position and arrival radius in meters.
- `locked radius hold|combat|guard` — current WeaponCore locked target.
- `me radius hold|combat|guard` — sender position plus configured offset.
- `stop` — cancel orders.
- `weapons on|off` — toggle weapons; subsequent combat orders enable them.

Use `guard` to defend the assigned point after arrival. For example, `multicast Ships me 25 guard` sends each ship to its formation position with a 25 m arrival radius. The location is a snapshot. IMCCombatAI 2.0.0 or later is required for guard orders. Older receivers ignore them.

Use invariant decimal notation. Addresses can be numeric IGC addresses or aliases.

## PB CustomData

The PB generates an empty alias section, a zero offset and a commented fleet example. The example below shows an active configuration.

```ini
[Aliases]
; Alias to receiver Address from its CustomData.
Ship1=96955335752707217
Ship2=76288906331760624

[IMCCombatAI.Sender]
; Sender-grid meters: right, up, backward.
Offset=0 0 0

[Fleet.Ships]
; Comma-separated aliases or addresses.
Members=Ship1,Ship2

[Formation.Ships]
; Unique offsets for each member in meters.
; Hold: sender-grid axes; combat: approach-relative axes, scaled to fit radius.
Ship1=250 -150 0
Ship2=-250 150 0
```

Fleets reject duplicate addresses or formation offsets. Uses the IMCCombatAI IGC tag.
