# Space Engineers Scripts

Independent Space Engineers 1 programmable block scripts, maintained together for shared development conventions and reusable implementation knowledge.

- [IMCAlarm](IMCAlarm/README.md) — WeaponCore hostile-target alarms.
- [IMCAimbot](IMCAimbot/README.md) — pilot-controlled WeaponCore focus tracking.
- [IMCCombatAI](IMCCombatAI/README.md) — drone navigation and combat control.
- [IMCSender](IMCSender/README.md) — drone orders and fleet formations.
- [IMCTorpedo](IMCTorpedo/README.md) — WeaponCore torpedo guidance and distance actions.
- [IMCFlightControl](IMCFlightControl/README.md) — cruise, ascent and displacement recovery.
- [InventoryLCD](InventoryLCD/README.md) — inventory totals on LCDs.
- [RefineryOrganizer](RefineryOrganizer/README.md) — balanced refinery ore distribution.

Run deploy.bat to copy all scripts into %APPDATA%\SpaceEngineers\IngameScripts\local. Select the corresponding local script in the in-game programmable block editor and compile, or paste Script.cs directly. Configure CustomData using the script README.

Add scripts in a new root directory containing Script.cs and README.md. Deployment discovers them automatically. Follow AGENTS.md for development and independent semantic versioning.
