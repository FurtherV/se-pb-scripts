# InventoryLCD

Counts accessible inventories on the PB grid and displays totals and quotas on tagged standalone LCDs. Linked panels support overflow and scrolling.

## Commands

- `reset` — schedule fresh discovery and reset scrolling.
- `config` — restore PB defaults, preserve unrelated settings.
- `fast` — run one accelerated count/display cycle.

## PB CustomData

```ini
[InventoryLCD]
; Nonempty case-sensitive LCD name substring.
LCDTag=[Inventory]
; Positive finite seconds between scans and scroll steps.
RefreshSeconds=2
ScrollSeconds=2
```

## LCD CustomData

```ini
[InventoryLCD]
; Exact unique name of next tagged panel; blank for standalone/end.
NextLCD=

[Items]
; Case-sensitive Category/Subtype, no MyObjectBuilder_ prefix.
; Bare entries show quantity; positive quota shows amount / quota.
Ore/Iron
Component/SteelPlate=1000
; Category wildcard expands matching inventory types; optional per-type quota.
Ingot/*=10000
```

Root panel defines rows for its chain. Rows sort by quota or amount, then subtype. Invalid or inactive chains retain previous text. Counting sleeps when no active chains remain. See [testing notes](TESTING.md).
