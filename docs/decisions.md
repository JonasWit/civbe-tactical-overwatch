# Architectural Decisions

## ADR-001: Load Lua Adapters via `InGameUIAddin` Instead of Overriding `InGame.lua`

- **Problem:** Overriding `InGame.lua` via VFS causes conflicts with virtually every other UI mod for *Civilization: Beyond Earth*.
- **Decision:** Register `UI/InGame/SentryOverwatch.lua` and `UI/InGame/AutoHunt.lua` as `<EntryPoint type="InGameUIAddin">` entries in `.modinfo`, while marking `SentryOverwatchCore.lua` and `AutoHuntCore.lua` as `import="1"` so `include(...)` resolves via CivBE's VFS.
- **Rejected alternatives:**
  - Overriding `InGame.lua` with `include(...)` calls — rejected due to unnecessary mod incompatibility.
- **Consequences:** `InGame.lua` stays untouched. Only `UnitPanel.lua` uses a VFS override (`import="1"`).

## ADR-002: Target Rising Tide (`Expansion1`) for `UnitPanel.lua`

- **Problem:** Base CivBE (`77,534` bytes) and *Rising Tide* (`84,658` bytes) ship incompatible `UnitPanel.lua` files (aquatic cities, orbital UI, Rising Tide unit actions).
- **Decision:** Base `mod/UI/InGame/WorldView/UnitPanel.lua` on *Rising Tide* and declare Rising Tide (`54D2B257-C591-4045-8F17-A69F033166C7`) as a `<Dependency>` in `.modinfo`.
- **Rejected alternatives:**
  - Shipping Base CivBE `UnitPanel.lua` — rejected because it breaks Rising Tide UI.
  - Maintaining two separate mod packages — deferred until there is demand for a Base-only release.
- **Consequences:** Mod requires *Rising Tide* and may conflict with other mods that replace `UnitPanel.lua`.

## ADR-003: Bilingual Localization (`en_US` + `pl_PL`) via `<UpdateDatabase>`

- **Problem:** Hardcoded single-language strings in `UnitPanel.lua` degrade UX for international players.
- **Decision:** Externalize all custom button titles, tooltips, and status banners to `TXT_KEY_TOW_*` keys loaded via `<UpdateDatabase>` from `Text/ModText_en_US.xml` and `Text/ModText_pl_PL.xml`, enforced by `ModPackageTests`.
- **Rejected alternatives:**
  - Hardcoded English or Polish strings inside Lua — rejected for maintainability and accessibility.
- **Consequences:** English and Polish game clients automatically display native text without Lua changes.

## ADR-004: In-Process MoonSharp BDD Harness & Manifest Tests Instead of Headless Live-Game E2E

- **Problem:** *Civilization: Beyond Earth* is a proprietary DirectX desktop binary with no headless test runner or scriptable CI launch harness.
- **Decision:** Verify all pure Lua 5.1 decision logic with xUnit + MoonSharp core tests, verify engine-adapter behavior via an in-process fake CivBE runtime harness (including real CivBE API contracts such as `CanEmbark(plot)`, `MISSION_SLEEP` rejection on fortifiable units, and `PROMOTION_MUST_SET_UP`), and verify `.modinfo` XML, MD5 hashes, localization coverage, and release `.zip` contents automatically in `scripts/check.ps1`.
- **Rejected alternatives:**
  - Automated GUI/DirectX E2E driving Steam + CivBE — rejected as brittle and impossible in headless CI.
- **Consequences:** Core logic, adapters, and packaging are deterministically verified in <1 second; live-game verification of new `.modinfo` releases requires a manual launch check in CivBE's Mods menu.

## ADR-005: Detect Manual City Production Overrides via `expectedOrder` State Without Modifying `ProductionPopup.lua`

- **Problem:** When a player manually picks a Unit, Wonder, or different Building in a city with Auto-Build enabled, Auto-Build must immediately turn OFF. Overriding `ProductionPopup.lua` would add another VFS conflict surface.
- **Decision:** Track `expectedOrder` (plus transient `replacingOrder` for async `Game.CityPushOrder` replacement of City Processes) per city in `AutoBuildCore` and compare it against live city production on `Events.SerialEventCityInfoDirty`, `GameEvents.PlayerDoTurn`, and `LuaEvents.AutoBuild_QueryCity`. Any non-IDLE production differing from `expectedOrder` (and `replacingOrder`) immediately cancels Auto-Build.
- **Rejected alternatives:**
  - Overriding `ProductionPopup.lua` to emit a custom cancel event — rejected to avoid unnecessary VFS conflicts.
- **Consequences:** Works across all manual production paths (ProductionPopup, queue edits, buying) with zero edits to `ProductionPopup.lua`.

## ADR-006: Persist Tactical Modes in `.CivBESave` via `CvPlayer::ScriptData` with `[TOW_V1]` Block Isolation

- **Problem:** Unit and city automation modes (`AutoHunt`, `SentryOverwatch`, `AutoBuild`) previously lived only in Lua session memory and were lost whenever a player saved and reloaded a `.CivBESave` file.
- **Decision:** Introduce `TacticalStateStoreCore.lua` (pure deterministic ASCII serializer/deserializer with `[TOW_V1]...[/TOW_V1]` delimiter isolation) and `TacticalStateStore.lua` (VFS `import="1"`). Primary backend reads/writes `Players[playerID]:GetScriptData()` / `SetScriptData(str)` directly (preserving any unrelated text outside `[TOW_V1]...[/TOW_V1]`), with automatic fallback to `Modding.OpenSaveData()`. Every `SaveSection` re-reads live `ScriptData` before merging its own section so separate `InGameUIAddin` Lua contexts (`SentryOverwatch`, `AutoHunt`, `AutoBuild`) never overwrite each other.
- **Rejected alternatives:**
  - `Modding.OpenSaveData()` as the sole backend — rejected as primary because synchronous SQLite writes on every toggle add latency and may behave differently in non-modded local asset setups; kept as automatic fallback instead.
  - Raw `SetScriptData` without delimiters — rejected because it would overwrite any scenario or third-party mod using `CvPlayer::ScriptData`.
- **Consequences:** All active tactical modes survive quicksaves, autosaves, and manual saves while preserving `AffectsSavedGames = 0` (removing the mod never breaks `.CivBESave` loading).


