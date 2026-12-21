# In-game validation

## Deferred startup checks pending

1. Compile or recompile the script and check for zero errors and warnings. Verify the constructor schedules Update10 and initialization takes place on the first invocation.
2. Allow the PB to start automatically. Verify Update10 callbacks continue and an active tagged LCD eventually displays inventory totals.
3. Run `reset`, `config`, and `fast` separately after compilation. Verify the command succeeds and initialization proceeds on the following callback.
4. Verify the Update100 sleep and Update10 wake behavior after startup.

## LCD sorting checks pending

1. Compile the script in the programmable block and check for zero errors and warnings.
2. Configure `Ore/*`, `Component/SteelPlate=500`, and `Component/Computer=100`. Stock 750 iron ore and 300 nickel ore. Verify the order is Iron, SteelPlate, Nickel, Computer, even when both components are absent.
3. Raise nickel ore to 750 and check that Iron precedes Nickel. Raise nickel above 750 and check that it moves to the top after the next completed scan. Verify the same order across linked panels.

The LCD power change has been statically reviewed against the PB interfaces: `IMyTextPanel` inherits `IMyFunctionalBlock.Enabled` and `IMyCubeBlock.IsWorking`. Runtime code remains a comment-free, C# 6-compatible PB body. Power checks use the existing instruction guard and a 64-step limit per invocation.

## Verified in-game: 2026-11-07

Tested in the user's single-player world through the game connection, using a separate temporary grid with a battery, programmable block, cargo container, and 70 LCDs. The exact repository `Script.cs` compiled through the programmable block with zero compiler diagnostics: zero errors and zero warnings. No runtime script changes were needed.

- Baseline: wildcard ore expansion and explicit item/quota rows displayed correctly. A root with two followers and a standalone display ran independently.
- Disabled the root, first follower, and second follower separately. All three chain members retained text and manual font size while the standalone display updated.
- Disabled all selected displays during `count`, `aggregate`, `expand`, and `idle`. No completed totals were published and no new display text appeared while inactive. Periodic discovery continued.
- Added 11 iron ore while all displays were off. Re-enabling a complete chain automatically started a fresh count and published exactly 1,245 ore from the original 1,234.
- A 70-panel chain stayed frozen with its last follower disabled. After enabling the follower, bounded power checks spanned callbacks and the counting/display pass completed. The initial 30-second test window expired before completion; subsequent observation confirmed completion and correct root output. The largest Echo instruction count sampled during the follow-up was 390/50,000; this is a sampled status value, not a measurement of every invocation's final instruction count.
- A 120-row root filled both followers and scrolled. Disabling a follower froze the entire chain's scroll offset and queued text while the standalone display remained active. Re-enabling the follower resumed scrolling.
- LCD writes are deferred by the engine: `WriteText` updates a pending buffer, whereas `GetText` reads committed text. An initial immediate-text assertion caught a pre-shutdown write being committed later. Checking the pending buffers confirmed no new writes occurred while inactive; committed text then matched those buffers.
- An enabled follower damaged below its functional threshold made the entire chain inactive, with no new queued writes. Its original integrity was restored afterward.
- `reset`, `config`, and `fast` deferred initialization and retained the all-off gate. `config` preserved an unrelated INI section. All four demo LCDs were restored to enabled operation afterward.

The temporary test grid was removed after testing at the user's request. Untested cases include isolated electrical power loss, block removal/renaming or configuration edits while asleep, and mechanical/docked-grid scope regressions. The disabled/nonfunctional checks exercise both conditions used by the power gate, but do not replace those remaining integration checks.

## Full regression checklist

1. Paste `Script.cs` into a programmable block. Compile with zero errors and zero warnings.
2. Configure a standalone tagged LCD and a separate root with two linked followers. With all panels enabled and powered, verify inventory totals, wildcard rows, fitting, and scrolling.
3. Turn off the standalone LCD. Verify its text and scroll position stop updating while the linked chain continues normally.
4. Turn off each member of the linked chain in turn, including the root. Verify no member of that chain receives text, layout, or scroll updates. Keep the standalone LCD on to verify other chains continue.
5. Turn all chains off during inventory counting, stack aggregation, wildcard expansion, and a display pass. Verify Echo reaches `No active LCD chains; waiting for rediscovery` and no inventory counting or display work continues. Periodic discovery and status callbacks are expected.
6. Change inventory amounts while all chains are off, then re-enable an entire chain. Allow `RefreshSeconds`, bounded discovery, and a full counting cycle. Verify the new totals appear automatically, with no partial abandoned count published.
7. Leave one follower off while enabling the root and other followers. Verify the chain remains inactive. Repeat with a member unpowered or nonfunctional.
8. While asleep, add a tagged LCD, rename/remove a member, edit configuration, and try `reset`, `config`, and `fast`. Verify automatic rediscovery, explicit grid scope, chain validation, and normal command behavior. Fast mode must retain the chain power gate.
9. Use more than 64 tagged panels and a long linked chain. Verify power checks span callbacks within instruction limits, inactive chains do no display work, and active chains eventually progress.

## Update100 sleep cadence: verified 2026-11-07

The updated repository script compiled in-game with zero errors and zero warnings. Tests used a separate powered temporary grid with a programmable block and a two-panel chain.

- A fully active chain ran at exactly `Update10`.
- Disabling its follower put the script at exactly `Update100`.
- Sleeping rediscovery retained `Update100`, and the completed totals version remained unchanged.
- Re-enabling the follower automatically restored exactly `Update10` after rediscovery and chain validation.
- Each of `reset`, `config`, and `fast` immediately restored `Update10` and deferred initialization to the next invocation. With the follower still disabled, each command subsequently returned to `Update100`.

The temporary cadence test grid was removed afterward. Sleeping discovery intentionally runs more slowly: automatic wake-up includes the refresh wait and the bounded discovery/validation callbacks at Update100. Actual elapsed-time accounting remains unchanged. The earlier 70-panel and scrolling tests were not repeated for this cadence-only change.
