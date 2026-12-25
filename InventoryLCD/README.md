# InventoryLCD

Counts accessible inventories in tagged blocks on the PB grid and displays totals and quotas on tagged standalone LCDs. Linked panels support overflow and scrolling.

## Commands

- `reset` — schedule fresh discovery and reset scrolling.
- `config` — restore PB defaults, preserve unrelated settings.
- `fast` — run one accelerated count/display cycle.

## PB CustomData

```ini
[InventoryLCD]
; Nonempty case-sensitive LCD name substring.
LCDTag=[Inventory]
; Comma-separated case-sensitive inventory block name substrings. Any match counts once.
InventoryTags=[Inventory]
; Positive finite seconds between scans and scroll steps.
RefreshSeconds=2
ScrollSeconds=2
```

For multiple inventory tags, use e.g. `InventoryTags=[Cargo],[Components],[Ore]`. Existing configurations default to `[Inventory]`; add that tag to inventory block names or configure your own tags.

## LCD CustomData

```ini
[InventoryLCD]
; Exact unique name of next tagged panel; blank for standalone/end.
NextLCD=
; true sorts by quota or amount; false follows config order (wildcards alphabetical).
SortByAmount=true

[Items]
; Case-sensitive Category/Subtype, no MyObjectBuilder_ prefix.
; Bare entries show quantity; positive quota shows a separate quota column.
Ore/Iron
Component/SteelPlate=1000
; Category wildcard expands matching inventory types; optional per-type quota.
; Each item type appears once; the first matching entry wins.
Ingot/*=10000
```

Every active panel uses Monospace with aligned Item and Amount columns, an optional Quota column when any displayed item has a quota, and a header separator. Root panel defines rows and sorting for its chain. Set SortByAmount=false on the root to preserve item configuration order, with wildcard matches alphabetical within their entry. The default sorts by quota or amount, then subtype. Invalid or inactive chains retain previous text. Counting sleeps when no active chains remain. See [testing notes](TESTING.md).
