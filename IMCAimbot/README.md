# IMCAimbot

For piloted ships with WeaponCore, one same-grid remote facing the guns and working gyros. Install separately from IMCCombatAI. Startup and `reload` clear all same-grid gyro overrides and start idle.

Run `aim on` to follow your selected focus. Translation and roll remain available. Fire manually. Run `aim off` before disabling the PB. Use `reload` after block or setting changes.

```ini
[IMCAimbot]
; 0 for hitscan, otherwise inherited-velocity projectile speed in m/s.
ProjectileSpeed=0
```
