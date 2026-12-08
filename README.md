# CivBE Tactical Overwatch

A tactical automation mod for **Sid Meier's Civilization: Beyond Earth – Rising Tide** that adds persistent reactive **Overwatch** (Land/Naval, Air, and Orbital) and two autonomous combat modes (**Extermination** and **Auto-Attack (War)**).

Includes full **English (`en_US`)** and **Polish (`pl_PL`)** in-game localization. Save-game safe (`AffectsSavedGames = 0`) — contains **no** XML balance changes.

---

## Features

### 1. Persistent Reactive Overwatch (Model A — max 1 shot per turn cycle)

| Domain | How to Activate | Behavior |
| --- | --- | --- |
| **Land & Naval Ranged** | Built-in **Alert** (`MISSION_ALERT`) | Fires reactively during enemy turns when a hostile unit (war enemy, including civilians, or Alien) moves into sight and range. Auto-fires at the end of your turn if an enemy remains in range (priority: lowest HP → nearest → lowest ID). Persists after firing and even if attacked; cancelled by manual move, manual attack, or Hold/Skip/Sleep/Heal. |
| **Air Units** (`DOMAIN_AIR`) | **Air Overwatch** toggle button | Launches reactive or turn-end air strikes with a built-in survivability check: strikes only when `0` visible enemy interceptors cover the target and expected survival HP is `>= 15 HP` (with a `1.25x` counter-damage safety margin). Moving a **Carrier** keeps Air Overwatch active and updates position; manual rebasing or Intercept cancels it. |
| **Attacking Orbital Units** (Orbital Laser, Planet Carver, Rocktopus in orbit) | **Orbital Overwatch** toggle button | Fires reactively during enemy turns or at end of your turn at targets inside orbital range, including the tile **directly beneath** the satellite (`dist == 0`). Automatically cleans up on deorbit. |

### 2. Autonomous Combat Modes (Land / Naval / Hover Combat Units)

| Mode | Toggle Button | Behavior |
| --- | --- | --- |
| **Extermination** (`Eksterminacja`) | Green toggle in Unit Panel | Autonomously explores fog of war, hunts Aliens, and walks onto empty Alien Nests to destroy them (land units clear land nests; naval & hover units clear ocean nests). |
| **Auto-Attack (War)** (`Autoatak (Wojna)`) | Green toggle in Unit Panel | Autonomously hunts units and advances toward cities of civilizations you are at war with. Never attacks Aliens or neutral factions and never trespasses closed neutral borders. |

**Shared Autonomous Combat Rules:**
- **Ranged & Artillery:** Ranged units always fire from range (`RangeStrike`); siege/artillery units with `PROMOTION_MUST_SET_UP` automatically deploy (`MISSION_SET_UP_FOR_RANGED_ATTACK`) when a winnable target enters range.
- **Smart Retreat & Healing:** Engages only when predicted combat is winnable (`>= 15 HP` remaining after a `1.25x` variance buffer). If every visible fight is a loss (or a ranged unit drops to `<= 35 HP` with an adjacent threat), retreats to the **nearest friendly city** (preferring coastal/aquatic cities for naval units) and heals until `>= 80 HP`.
- **Clean Turn Flow:** Runs automatically on turn start (`GameEvents.PlayerDoTurn`) and immediately on toggle; automatically handles fortifiable units (infantry/artillery) so they never hang the End Turn button. Cancelled cleanly by clicking again, switching modes, or moving the unit manually.

### 3. City Auto-Build Buildings (City Screen)

- **Toggle button inside CityView** (top-right **Production Management** box): **Auto-Build Buildings** (`Autobudowa budynków`).
- **Priority 1 — Native Advisor Recommendations:** Calls `Game.SetAdvisorRecommenderCity(city)` and evaluates CivBE's 5 advisors (`Economic`, `Military`, `Science`, `Culture`, `Growth`). Picks the normal building recommended by the most advisors (tie-break: cheapest production cost → lowest ID).
- **Priority 2 — Cheapest Normal Building:** If no advisor recommends any constructible normal building, automatically queues the cheapest constructible normal building.
- **Immediate Queueing & City Process Replacement:** Immediately queues a normal building when enabled on an idle city or a city running a City Process (Energy / Science / Culture); lets an in-progress Unit, Wonder, or Building finish first before taking over. Automatically replaces a City Process on future turns too if a new tech unlocks a normal building.
- **Strictly Normal Buildings Only:** Never builds World Wonders, National Wonders, Projects, or Units.
- **Clean Lifecycle:** When all currently unlocked normal buildings are built, leaves production idle to prompt you while staying enabled (automatically resumes when a new technology unlocks a building). Manually selecting any other production (including a City Process) immediately turns Auto-Build OFF for that city.

### 4. Save/Load Persistence (`.CivBESave`)

- All active modes (**Extermination**, **Auto-Attack (War)** including retreat/heal state, **Land/Naval/Air/Orbital Overwatch**, and **City Auto-Build**) are stored directly inside your `.CivBESave` file via `CvPlayer::ScriptData` (delimited `[TOW_V1]` block, with `Modding.OpenSaveData()` fallback) and restored automatically when loading a save.
- Keeps `AffectsSavedGames = 0` — disabling the mod never breaks existing saves.

---

## Installation (Players)

1. Download the latest release ZIP from [**GitHub Releases**](https://github.com/JonasWit/civbe-tactical-overwatch/releases) (e.g., `CivBE-Tactical-Overwatch-v1.2.1.zip`).
2. Extract the archive into your CivBE `MODS` folder:
   ```text
   Documents\My Games\Sid Meier's Civilization Beyond Earth\MODS\
   ```
   After extracting, you should have:
   ```text
   ...\MODS\CivBE Tactical Overwatch (v 5)\CivBE Tactical Overwatch (v 5).modinfo
   ```
3. Launch *Civilization: Beyond Earth – Rising Tide*, open **Mods**, enable **CivBE Tactical Overwatch**, click **Next**, and start or load a Single Player game.

---

## Compatibility & Notes

- **Requires:** *Rising Tide* expansion (`54D2B257-C591-4045-8F17-A69F033166C7`).
- **Mod compatibility:** Uses `<EntryPoint type="InGameUIAddin">` so `InGame.lua` is **not** modified. Replaces `UnitPanel.lua`, `CityView.xml`, and `CityView.lua` via VFS (`import="1"`), so it may conflict with other mods that replace those UI files.
- **Save games:** `AffectsSavedGames = 0` — safe to enable/disable on existing saves; active unit and city modes persist inside `.CivBESave`.
- **Steam Achievements:** As with any official CivBE mod launched via the in-game **Mods** menu, Steam achievements are disabled by the game engine while mods are active.

---

## Development & Verification

This repository follows a functional-core / thin-adapter architecture with an automated xUnit + MoonSharp (Lua 5.1) test suite covering pure decision cores, simulated CivBE runtime behavior, bilingual localization completeness, `.modinfo` MD5 integrity, and ZIP packaging.

**Prerequisites:** PowerShell 5.1+ (Windows) and .NET 10 SDK.

Run the single check command (builds `dist/` package + runs all automated tests):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\check.ps1
```

Build only the `.modinfo` folder and release ZIP:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-release.ps1 -Version 1.2.1 -ModVersion 5
```

## License

[MIT](LICENSE)
