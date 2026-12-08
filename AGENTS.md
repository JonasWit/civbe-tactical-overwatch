# Repository Agent Instructions

Project-specific instructions for **CivBE Tactical Overwatch** (*Sid Meier's Civilization: Beyond Earth – Rising Tide* mod).

## Single Check Command

Run this before declaring any change complete:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check.ps1
```

This builds the `.modinfo` package and release `.zip` into `dist/` and runs all unit, BDD, localization, and manifest integrity tests (`tests/TacticalOverwatchTests`).

## Architecture

- **Pure functional cores (Lua 5.1, zero CivBE globals):**
  - `mod/UI/InGame/SentryOverwatchCore.lua`
  - `mod/UI/InGame/AutoHuntCore.lua`
  - `mod/UI/InGame/AutoBuildCore.lua`
- **Thin CivBE engine adapters (`InGameUIAddin` entry points):**
  - `mod/UI/InGame/SentryOverwatch.lua`
  - `mod/UI/InGame/AutoHunt.lua`
  - `mod/UI/InGame/AutoBuild.lua`
- **UI integration (VFS overrides for Rising Tide):**
  - `mod/UI/InGame/WorldView/UnitPanel.lua` (localized via `TXT_KEY_TOW_*`)
  - `mod/UI/InGame/CityView/CityView.xml` & `CityView.lua` (localized via `TXT_KEY_TOW_AUTOBUILD_*`)
- **Bilingual text tables (`UpdateDatabase`):**
  - `mod/Text/ModText_en_US.xml`
  - `mod/Text/ModText_pl_PL.xml`

## Rules

- Keep core logic pure and covered by unit tests before modifying adapters.
- Never hardcode local Steam paths in repository code or tests.
- Never hardcode user-facing strings in `UnitPanel.lua`; add matching `TXT_KEY_TOW_*` rows in both `ModText_en_US.xml` and `ModText_pl_PL.xml`.
- Record new architectural decisions in `docs/decisions.md`.
