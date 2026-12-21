# Agent instructions

- Read the root README and relevant script README. Search sibling scripts for proven approaches before implementing new behavior.
- Target Space Engineers 1 programmable blocks, C# 6 and whitelisted PB APIs. Keep each Script.cs independently pasteable as the Program body, without outer classes, namespaces or imports. Avoid external dependencies and standalone build infrastructure.
- Use the se-dev skill and se-dev-game-code for uncertain APIs. Read its SKILL.md and CommandExecution.md before searches, verify inherited interfaces and whitelist compatibility, and keep reference data external and read-only.
- The Program constructor must only set the initial Runtime.UpdateFrequency. Defer configuration, discovery, state restoration, callbacks and other initialization to the first Main invocation.
- Change update frequency dynamically as needed. Prefer the slowest suitable cadence, using Update1 only when necessary. The game targets 60 simulation ticks per second. Scripts must leave sufficient time for the rest of the game simulation to meet that target and avoid termination for exceeding execution limits. Minimize instructions and execution time per game tick as well as sustained CPU usage. Choose script execution frequency according to actual workload requirements.
- Spread expensive work across ticks using resumable stages and bounded batches. Use predictable work limits and small batches to keep each invocation within the instruction budget. Prioritize responsive control and emergency commands. Use elapsed game time and avoid catch-up bursts.
- Cache and revalidate blocks, reuse collections and avoid repeated scans, allocations, sorting, parsing and LCD writes. Default to exact PB-grid scope. Handle unavailable blocks, invalid settings and failed operations. Preserve unrelated CustomData and avoid exclusive ownership assumptions.
- Keep Echo concise. Start every Main invocation with the script name and version; show previous execution time, followed by Runtime.CurrentInstructionCount / Runtime.MaxInstructionCount on a separate line to inform the user of work performed. Use these instruction counters only for diagnostic logging; control workload through bounded batches and resumable stages.
- Keep each script's README brief and synchronized with its commands and commented CustomData examples.
- Review PB compatibility, instruction usage, grid scope and failure handling. Compile in-game with zero errors and warnings and test changed behavior when accessible. Report unperformed checks.

## Versions

- Each script has a first constant named Version, declared as const string Version = "1.0.0"; for new scripts. Display it in Echo.
- Follow https://semver.org/ with an extended PATCH rule. MAJOR for incompatible public API or behavior changes, MINOR for compatible features or deprecations, PATCH for every other Script.cs change, including comments, formatting, renames, text changes and optimizations. Commands, configuration, documented behavior and communication protocols form the public API.
- Increment the highest applicable component once per completed change, resetting lower components to zero. Increment only modified scripts, including the version change in the same commit. Documentation and tooling alone require no increment.

## Commits

- Follow https://www.conventionalcommits.org/en/v1.0.0/#summary after the initial commit.
- Use exact subproject directory names as mandatory scopes. Split unrelated changes into separate commits. For inseparable related changes, list all affected scopes with commas and no spaces, e.g. feat(IMCAlarm,IMCFlightControl): add coordinated response.
- Use repo for repository-wide changes. Mark breaking changes with ! or a BREAKING CHANGE footer.
