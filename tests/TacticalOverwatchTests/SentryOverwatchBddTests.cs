using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// In-process BDD tests exercising SentryOverwatch.lua across the fake CivBE runtime boundary.
/// </summary>
public sealed class SentryOverwatchBddTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "SentryOverwatchCore.lua");

    private static readonly string AdapterLuaPath = RepoPaths.ModFile("UI", "InGame", "SentryOverwatch.lua");

    private const string FakeCivBeHarnessLua = @"
        MissionTypes = {
            MISSION_MOVE_TO = 1,
            MISSION_SLEEP = 2,
            MISSION_SKIP = 4,
            MISSION_ALERT = 10,
            MISSION_RANGE_ATTACK = 20
        }
        ActivityTypes = {
            ACTIVITY_AWAKE = 0,
            ACTIVITY_HOLD = 1,
            ACTIVITY_SLEEP = 2,
            ACTIVITY_HEAL = 3,
            ACTIVITY_SENTRY = 4,
            ACTIVITY_INTERCEPT = 5
        }
        DomainTypes = {
            DOMAIN_SEA = 0,
            DOMAIN_AIR = 1,
            DOMAIN_LAND = 2,
            DOMAIN_IMMOBILE = 3,
            DOMAIN_HOVER = 4
        }
        GameDefines = { MAX_MAJOR_CIVS = 8 }

        local function makeEvent()
            local listeners = {}
            return {
                Add = function(fn) table.insert(listeners, fn) end,
                Fire = function(...)
                    for _, fn in ipairs(listeners) do fn(...) end
                end
            }
        end

        GameEvents = {
            UnitSetXY = makeEvent(),
            PlayerDoTurn = makeEvent()
        }
        AirStateChangedLog = {}
        local function makeLuaEvent()
            local listeners = {}
            return setmetatable({
                Add = function(fn) table.insert(listeners, fn) end
            }, {
                __call = function(_, ...)
                    for _, fn in ipairs(listeners) do fn(...) end
                end
            })
        end
        LuaEvents = {
            SentryOverwatch_ToggleAirUnit = makeLuaEvent(),
            SentryOverwatch_QueryAirUnit = makeLuaEvent(),
            SentryOverwatch_AirStateChanged = makeLuaEvent(),
            SentryOverwatch_ToggleOrbitalUnit = makeLuaEvent(),
            SentryOverwatch_QueryOrbitalUnit = makeLuaEvent()
        }
        LuaEvents.SentryOverwatch_AirStateChanged.Add(function(pid, uid, enabled)
            table.insert(AirStateChangedLog, { playerID = pid, unitID = uid, enabled = enabled })
        end)
        PopupLog = {}
        Events = {
            AddPopupTextEvent = function(worldPos, text, delay)
                table.insert(PopupLog, { pos = worldPos, text = text, delay = delay })
            end,
            ActivePlayerTurnStart = makeEvent(),
            ActivePlayerTurnEnd = makeEvent()
        }
        function Vector2(x, y) return { x = x, y = y } end
        function ToHexFromGrid(v) return v end
        function HexToWorld(v) return v end
        Game = {
            GetActiveTeam = function() return 0 end,
            GetActivePlayer = function() return 0 end
        }
        PrintLog = {}
        function print(msg) table.insert(PrintLog, tostring(msg)) end

        Teams = {}
        Players = {}
        Plots = {}
        Map = {
            GetPlot = function(x, y) return Plots[x .. ',' .. y] end,
            GetPlotXY = function(baseX, baseY, dx, dy)
                return Plots[(baseX + dx) .. ',' .. (baseY + dy)]
            end,
            PlotDistance = function(x1, y1, x2, y2)
                return math.max(math.abs(x1 - x2), math.abs(y1 - y2))
            end
        }

        function MakePlot(x, y, visibleTeams, unitsOnPlot)
            local p = {
                x = x, y = y,
                visible = visibleTeams or {},
                units = unitsOnPlot or {},
                IsVisible = function(self, teamID) return self.visible[teamID] == true end,
                GetX = function(self) return self.x end,
                GetY = function(self) return self.y end,
                GetNumUnits = function(self) return #self.units end,
                GetUnit = function(self, idx) return self.units[idx + 1] end
            }
            Plots[x .. ',' .. y] = p
            return p
        end

        function MakeTeam(id, warWith)
            local t = {
                id = id,
                warWith = warWith or {},
                IsAtWar = function(self, otherTeamID) return self.warWith[otherTeamID] == true end
            }
            Teams[id] = t
            return t
        end

        function MakeUnit(opts)
            local u = {
                id = opts.id,
                owner = opts.owner,
                team = opts.team or opts.owner,
                x = opts.x or 0,
                y = opts.y or 0,
                range = opts.range or 2,
                maxMoves = opts.maxMoves or 2,
                name = opts.name or ('Unit_' .. tostring(opts.id)),
                activity = opts.activity or ActivityTypes.ACTIVITY_AWAKE,
                domain = opts.domain or DomainTypes.DOMAIN_LAND,
                maxHP = opts.maxHP or 100,
                damage = opts.damage or 0,
                dead = opts.dead or false,
                delayedDeath = opts.delayedDeath or false,
                embarked = opts.embarked or false,
                orbital = opts.orbital or false,
                inOrbit = opts.inOrbit or false,
                ranged = (opts.ranged ~= nil) and opts.ranged or ((opts.range or 2) > 0),
                outOfAttacks = opts.outOfAttacks or false,
                moves = opts.moves or 2,
                xp = 0,
                canStrikeAt = opts.canStrikeAt,
                rangeStrikeBehavior = opts.rangeStrikeBehavior,
                pushMissionBehavior = opts.pushMissionBehavior,
                fallbackDamage = opts.fallbackDamage or 30,
                airCombatDamage = opts.airCombatDamage or 32,
                airDefenseDamage = opts.airDefenseDamage or 15,
                interceptorCount = opts.interceptorCount or 0,
                cargo = opts.cargo or false,
                transportUnit = opts.transportUnit,
                rejectSleepMission = opts.rejectSleepMission or false,
                rangeStrikeCalls = {},
                changeDamageCalls = {},
                pushMissionCalls = {},
                GetID = function(self) return self.id end,
                GetOwner = function(self) return self.owner end,
                GetTeam = function(self) return self.team end,
                GetX = function(self) return self.x end,
                GetY = function(self) return self.y end,
                Range = function(self) return self.range end,
                MaxMoves = function(self) return self.maxMoves end,
                GetName = function(self) return self.name end,
                GetActivityType = function(self) return self.activity end,
                GetDomainType = function(self) return self.domain end,
                GetMaxHitPoints = function(self) return self.maxHP end,
                GetDamage = function(self) return self.damage end,
                GetCurrHitPoints = function(self) return math.max(0, self.maxHP - self.damage) end,
                IsDead = function(self) return self.dead end,
                IsDelayedDeath = function(self) return self.delayedDeath end,
                IsEmbarked = function(self) return self.embarked end,
                IsOrbitalUnit = function(self) return self.orbital end,
                IsInOrbit = function(self) return self.inOrbit end,
                IsRanged = function(self) return self.ranged end,
                IsOutOfAttacks = function(self) return self.outOfAttacks end,
                IsCargo = function(self) return self.cargo end,
                GetTransportUnit = function(self) return self.transportUnit end,
                GetMoves = function(self) return self.moves end,
                SetMoves = function(self, m) self.moves = m end,
                SetMadeAttack = function(self, b) self.outOfAttacks = b end,
                PushMission = function(self, missionType, data1, data2)
                    table.insert(self.pushMissionCalls, { mission = missionType, x = data1, y = data2 })
                    if type(self.pushMissionBehavior) == 'function' then
                        self.pushMissionBehavior(self, missionType, data1, data2)
                    elseif missionType == MissionTypes.MISSION_ALERT and self.moves > 0 then
                        self.activity = ActivityTypes.ACTIVITY_SENTRY
                    elseif missionType == MissionTypes.MISSION_SLEEP and self.moves > 0 then
                        if not self.rejectSleepMission then
                            self.activity = ActivityTypes.ACTIVITY_SLEEP
                        end
                    elseif missionType == MissionTypes.MISSION_SKIP and self.moves > 0 then
                        self.moves = 0
                    end
                end,
                GetAirCombatDamage = function(self, defender, bIncludeRand, city)
                    if type(self.airCombatDamage) == 'function' then
                        return self.airCombatDamage(self, defender, bIncludeRand, city)
                    end
                    return self.airCombatDamage
                end,
                GetAirStrikeDefenseDamage = function(self, attacker, bIncludeRand)
                    if type(self.airDefenseDamage) == 'function' then
                        return self.airDefenseDamage(self, attacker, bIncludeRand)
                    end
                    return self.airDefenseDamage
                end,
                GetInterceptorCount = function(self, plot, defender, bLandOnly, bVisibleOnly)
                    if type(self.interceptorCount) == 'function' then
                        return self.interceptorCount(self, plot, defender, bLandOnly, bVisibleOnly)
                    end
                    return self.interceptorCount
                end,
                ChangeExperience = function(self, amount) self.xp = self.xp + amount end,
                CanRangeStrikeAt = function(self, x, y, bNeedsWar, bNoncombatAllowed)
                    if type(self.canStrikeAt) == 'function' then
                        return self.canStrikeAt(self, x, y, bNeedsWar, bNoncombatAllowed)
                    end
                    return self.canStrikeAt == true
                end,
                RangeStrike = function(self, x, y)
                    table.insert(self.rangeStrikeCalls, { x = x, y = y })
                    if type(self.rangeStrikeBehavior) == 'function' then
                        self.rangeStrikeBehavior(self, x, y)
                    end
                end,
                GetRangeCombatDamageVsUnit = function(self, target, bIncludeRand)
                    return self.fallbackDamage
                end,
                ChangeDamage = function(self, dmg, attackerPlayerID)
                    table.insert(self.changeDamageCalls, { dmg = dmg, attacker = attackerPlayerID })
                    self.damage = self.damage + dmg
                    if self.damage >= self.maxHP then
                        self.dead = true
                    end
                end
            }
            return u
        end

        function MakePlayer(opts)
            local units = opts.units or {}
            local unitMap = {}
            for _, u in ipairs(units) do unitMap[u.id] = u end
            local p = {
                id = opts.id,
                team = opts.team or opts.id,
                alive = opts.alive ~= false,
                alien = opts.alien or false,
                human = opts.human or false,
                units = units,
                IsAlive = function(self) return self.alive end,
                IsAlien = function(self) return self.alien end,
                IsHuman = function(self) return self.human end,
                GetTeam = function(self) return self.team end,
                GetUnitByID = function(self, id) return unitMap[id] end,
                Units = function(self)
                    local idx = 0
                    return function()
                        idx = idx + 1
                        return self.units[idx]
                    end
                end
            }
            Players[opts.id] = p
            return p
        end
    ";

    private static Script CreateHarness()
    {
        Assert.True(File.Exists(CoreLuaPath), $"Core Lua file not found: {CoreLuaPath}");
        Assert.True(File.Exists(AdapterLuaPath), $"Adapter Lua file not found: {AdapterLuaPath}");

        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.DoString(FakeCivBeHarnessLua);
        script.Globals["include"] = (Action<string>)(name =>
        {
            if (name == "SentryOverwatchCore")
            {
                script.DoString(File.ReadAllText(CoreLuaPath));
            }
        });
        script.DoString(File.ReadAllText(AdapterLuaPath));
        return script;
    }

    [Fact]
    public void GivenSentryRangerAndWarEnemy_WhenEnemyStepsIntoRange_ThenPrimaryRangeStrikeFiresOnceAndResetsOnNextTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakePlot(5, 5, { [0] = true })

            local enemy = MakeUnit({ id = 200, owner = 1, team = 1 })
            local ranger = MakeUnit({
                id = 100, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, x, y)
                    enemy.damage = enemy.damage + 35
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            -- First step into range triggers primary RangeStrike
            GameEvents.UnitSetXY.Fire(1, 200, 5, 5, 1)
            local afterFirst = (#ranger.rangeStrikeCalls == 1) and (enemy.damage == 35) and (#enemy.changeDamageCalls == 0)

            -- Second step in the same enemy turn must NOT fire again
            GameEvents.UnitSetXY.Fire(1, 200, 5, 5, 1)
            local afterSecond = (#ranger.rangeStrikeCalls == 1)

            -- Start of defender's next turn refreshes attacks and Overwatch tracker
            ranger.outOfAttacks = false
            ranger.moves = 2
            GameEvents.PlayerDoTurn.Fire(0)

            -- Enemy moves again on subsequent turn -> fires again
            GameEvents.UnitSetXY.Fire(1, 200, 5, 5, 1)
            local afterReset = (#ranger.rangeStrikeCalls == 2) and (enemy.damage == 70)

            return afterFirst and afterSecond and afterReset
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenBlockedRangeStrike_WhenAlienMovesIntoRange_ThenFallbackDamageXpMovesAndPopupExecute()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})
            MakePlot(7, 8, { [0] = true })

            local alien = MakeUnit({ id = 301, owner = 21, team = 21, name = 'Wolf Beetle' })
            local ranger = MakeUnit({
                id = 101, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                fallbackDamage = 42,
                -- Simulate RangeStrike doing nothing outside active turn
                rangeStrikeBehavior = function(self, x, y) end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            GameEvents.UnitSetXY.Fire(21, 301, 7, 8, 99)

            return (#ranger.rangeStrikeCalls == 1)
                and (#alien.changeDamageCalls == 1)
                and (alien.changeDamageCalls[1].dmg == 42)
                and (alien.damage == 42)
                and (ranger.outOfAttacks == true)
                and (ranger.moves == 0)
                and (ranger.xp == 2)
                and (#PopupLog == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenTwoSentriesInRange_WhenFirstSentryKillsTarget_ThenSecondSentryPreservesItsShot()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakePlot(4, 4, { [0] = true })

            local enemy = MakeUnit({ id = 205, owner = 1, team = 1, damage = 80 })
            local ranger1 = MakeUnit({
                id = 110, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, x, y)
                    enemy.damage = 100
                    enemy.dead = true
                    self.outOfAttacks = true
                end
            })
            local ranger2 = MakeUnit({
                id = 111, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, x, y)
                    self.outOfAttacks = true
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger1, ranger2 } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            GameEvents.UnitSetXY.Fire(1, 205, 4, 4, 1)

            return (#ranger1.rangeStrikeCalls == 1)
                and (#ranger2.rangeStrikeCalls == 0)
                and (ranger2.outOfAttacks == false)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenNeutralFactionUnit_WhenItEntersSentryRange_ThenSentryDoesNotFire()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(2, {})
            MakePlot(3, 3, { [0] = true })

            local neutralUnit = MakeUnit({ id = 400, owner = 2, team = 2 })
            local ranger = MakeUnit({
                id = 120, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 2, team = 2, units = { neutralUnit } })

            GameEvents.UnitSetXY.Fire(2, 400, 3, 3, 1)

            return (#ranger.rangeStrikeCalls == 0) and (neutralUnit.damage == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenNestedUnitSetXYDuringRangeStrike_WhenPrimaryFires_ThenReentrancyGuardPreventsRecursion()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakePlot(6, 6, { [0] = true })

            local enemy = MakeUnit({ id = 500, owner = 1, team = 1 })
            local ranger = MakeUnit({
                id = 130, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, x, y)
                    -- Simulate nested UnitSetXY event emitted inside combat resolution
                    GameEvents.UnitSetXY.Fire(1, 500, 6, 6, 1)
                    enemy.damage = enemy.damage + 25
                    self.outOfAttacks = true
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            GameEvents.UnitSetXY.Fire(1, 500, 6, 6, 1)

            return (#ranger.rangeStrikeCalls == 1) and (enemy.damage == 25)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenEnemyCivilianAtWar_WhenCivilianMovesIntoSentryRange_ThenCanRangeStrikeAtPassesNoncombatAllowedTrueAndFires()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakePlot(8, 2, { [0] = true })

            local worker = MakeUnit({ id = 600, owner = 1, team = 1, name = 'Worker' })
            local capturedArgs = {}
            local ranger = MakeUnit({
                id = 140, owner = 0, team = 0,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = function(self, x, y, bNeedsWar, bNoncombatAllowed)
                    capturedArgs = { x = x, y = y, needsWar = bNeedsWar, noncombat = bNoncombatAllowed }
                    return true
                end,
                rangeStrikeBehavior = function(self, x, y)
                    worker.damage = 50
                    self.outOfAttacks = true
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 1, team = 1, units = { worker } })

            GameEvents.UnitSetXY.Fire(1, 600, 8, 2, 1)

            return (capturedArgs.needsWar == false)
                and (capturedArgs.noncombat == true)
                and (#ranger.rangeStrikeCalls == 1)
                and (worker.damage == 50)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenOverwatchShotAgainstSurvivingAlien_WhenNextTurnStartsAndEnds_ThenSentryRestoresAutoFiresOnceAndDoesNotDoubleFireInEnemyTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local alien = MakeUnit({ id = 700, owner = 21, team = 21, x = 5, y = 5, name = 'Sea Dragon' })
            MakePlot(4, 5, { [0] = true }, {})
            MakePlot(5, 5, { [0] = true }, { alien })

            local ranger = MakeUnit({
                id = 150, owner = 0, team = 0, x = 4, y = 5, range = 2,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = function(self, tx, ty) return (tx == 5 and ty == 5) and (not self.outOfAttacks) end,
                rangeStrikeBehavior = function(self, tx, ty)
                    alien.damage = alien.damage + 40
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            -- Turn 1 enemy move triggers Overwatch shot #1 (alien survives at 60 HP)
            GameEvents.UnitSetXY.Fire(21, 700, 5, 5, 99)
            local afterShot1 = (#ranger.rangeStrikeCalls == 1) and (alien.damage == 40)

            -- Start of Turn 2: engine resets moves/attacks AND SentryAlert wakes unit to ACTIVITY_AWAKE
            ranger.outOfAttacks = false
            ranger.moves = 2
            ranger.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            -- Persistent sentry must restore ACTIVITY_SENTRY without firing prematurely
            local restoredOnStart = (ranger.activity == ActivityTypes.ACTIVITY_SENTRY) and (#ranger.rangeStrikeCalls == 1)

            -- Player clicks Next Turn without touching ranger -> auto-fires shot #2 from Turn 2 action
            Events.ActivePlayerTurnEnd.Fire()
            local afterTurnEndShot2 = (#ranger.rangeStrikeCalls == 2) and (alien.damage == 80) and (ranger.outOfAttacks == true)

            -- Model A: during Enemy Turn 2, alien moves again -> must NOT get a free 2nd shot this turn
            GameEvents.UnitSetXY.Fire(21, 700, 5, 5, 99)
            local noDoubleFire = (#ranger.rangeStrikeCalls == 2)

            -- Start of Turn 3: alien left range -> ranger gets fresh moves and is restored back to ACTIVITY_SENTRY
            Plots['5,5'].units = {}
            ranger.outOfAttacks = false
            ranger.moves = 2
            ranger.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()
            local restoredTurn3 = (ranger.activity == ActivityTypes.ACTIVITY_SENTRY)

            -- End of Turn 3 with no enemy in range -> preserves action for Overwatch in Enemy Turn 3
            Events.ActivePlayerTurnEnd.Fire()
            local preservedAction = (#ranger.rangeStrikeCalls == 2) and (ranger.outOfAttacks == false)

            -- Enemy enters range in Enemy Turn 3 -> Overwatch fires shot #3!
            Plots['5,5'].units = { alien }
            GameEvents.UnitSetXY.Fire(21, 700, 5, 5, 99)
            local firedTurn3Overwatch = (#ranger.rangeStrikeCalls == 3)

            return afterShot1 and restoredOnStart and afterTurnEndShot2 and noDoubleFire
                and restoredTurn3 and preservedAction and firedTurn3Overwatch
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenPersistentSentry_WhenPlayerMovesUnitOrSwitchesActivity_ThenPersistentOverwatchIsCancelled()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({ id = 710, owner = 1, team = 1, x = 5, y = 5 })
            MakePlot(4, 5, { [0] = true }, {})
            MakePlot(3, 5, { [0] = true }, {})
            MakePlot(5, 5, { [0] = true }, { enemy })

            local rangerMoved = MakeUnit({
                id = 160, owner = 0, team = 0, x = 4, y = 5, range = 2,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    enemy.damage = enemy.damage + 20
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })
            local rangerWoken = MakeUnit({
                id = 161, owner = 0, team = 0, x = 4, y = 5, range = 2,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    enemy.damage = enemy.damage + 20
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { rangerMoved, rangerWoken } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            -- Enemy enters range -> both fire Overwatch and become registered as persistent sentries
            GameEvents.UnitSetXY.Fire(1, 710, 5, 5, 1)

            -- Start of Turn 2: both restored to ACTIVITY_SENTRY
            rangerMoved.outOfAttacks = false; rangerMoved.moves = 2; rangerMoved.activity = ActivityTypes.ACTIVITY_AWAKE
            rangerWoken.outOfAttacks = false; rangerWoken.moves = 2; rangerWoken.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()
            local bothRestored = (rangerMoved.activity == ActivityTypes.ACTIVITY_SENTRY)
                and (rangerWoken.activity == ActivityTypes.ACTIVITY_SENTRY)

            -- Player manually moves rangerMoved to (3,5) and manually wakes rangerWoken (sets ACTIVITY_SLEEP)
            rangerMoved.x = 3; rangerMoved.y = 5; rangerMoved.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.UnitSetXY.Fire(0, 160, 3, 5, 1)
            rangerWoken.activity = ActivityTypes.ACTIVITY_SLEEP

            -- End of Turn 2: NEITHER unit should auto-fire!
            Events.ActivePlayerTurnEnd.Fire()

            -- Start of Turn 3: NEITHER unit should be forced back into ACTIVITY_SENTRY!
            rangerMoved.moves = 2; rangerMoved.activity = ActivityTypes.ACTIVITY_AWAKE
            rangerWoken.moves = 2; rangerWoken.activity = ActivityTypes.ACTIVITY_SLEEP
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            return bothRestored
                and (#rangerMoved.rangeStrikeCalls == 1)
                and (#rangerWoken.rangeStrikeCalls == 1)
                and (rangerMoved.activity == ActivityTypes.ACTIVITY_AWAKE)
                and (rangerWoken.activity == ActivityTypes.ACTIVITY_SLEEP)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenMultipleEnemiesAndNeutralInRangeAtTurnEnd_WhenSentryAutoFires_ThenItSelectsLowestHpHostileAndIgnoresNeutral()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakeTeam(2, {})

            local healthyEnemy = MakeUnit({ id = 801, owner = 1, team = 1, x = 5, y = 5, damage = 0 })
            local woundedEnemy = MakeUnit({ id = 802, owner = 1, team = 1, x = 6, y = 5, damage = 75 })
            local criticalNeutral = MakeUnit({ id = 803, owner = 2, team = 2, x = 4, y = 6, damage = 95 })

            MakePlot(4, 5, { [0] = true }, {})
            MakePlot(5, 5, { [0] = true }, { healthyEnemy })
            MakePlot(6, 5, { [0] = true }, { woundedEnemy })
            MakePlot(4, 6, { [0] = true }, { criticalNeutral })

            local ranger = MakeUnit({
                id = 170, owner = 0, team = 0, x = 4, y = 5, range = 2,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    self.outOfAttacks = true
                    self.moves = 0
                    if tx == 6 and ty == 5 then woundedEnemy.damage = 100; woundedEnemy.dead = true end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 1, team = 1, units = { healthyEnemy, woundedEnemy } })
            MakePlayer({ id = 2, team = 2, units = { criticalNeutral } })

            Events.ActivePlayerTurnEnd.Fire()

            return (#ranger.rangeStrikeCalls == 1)
                and (ranger.rangeStrikeCalls[1].x == 6)
                and (ranger.rangeStrikeCalls[1].y == 5)
                and (woundedEnemy.dead == true)
                and (criticalNeutral.damage == 95)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirUnit_WhenToggleAirOverwatchViaLuaEvents_ThenStateTogglesSleepsUnitAndReportsViaQuery()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local jet = MakeUnit({
                id = 900, owner = 0, team = 0, x = 2, y = 2, range = 6,
                domain = DomainTypes.DOMAIN_AIR,
                activity = ActivityTypes.ACTIVITY_AWAKE,
                moves = 2
            })
            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })

            local q1 = { enabled = false }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 900, q1)
            local beforeToggle = (q1.enabled == false)

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 900)
            local q2 = { enabled = false }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 900, q2)
            local afterEnable = (q2.enabled == true)
                and (jet.activity == ActivityTypes.ACTIVITY_SLEEP)
                and (#AirStateChangedLog == 1)
                and (AirStateChangedLog[1].enabled == true)

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 900)
            local q3 = { enabled = true }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 900, q3)
            local afterDisable = (q3.enabled == false)
                and (#AirStateChangedLog == 2)
                and (AirStateChangedLog[2].enabled == false)

            return beforeToggle and afterEnable and afterDisable
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirOverwatchEnabled_WhenEnemyMovesIntoRange_ThenSafeJetExecutesPrimaryMoveToOncePerTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({ id = 910, owner = 1, team = 1, x = 6, y = 2, airDefenseDamage = 18 })
            MakePlot(2, 2, { [0] = true }, {})
            MakePlot(6, 2, { [0] = true }, { enemy })

            local jet = MakeUnit({
                id = 901, owner = 0, team = 0, x = 2, y = 2, range = 6,
                domain = DomainTypes.DOMAIN_AIR,
                canStrikeAt = true,
                pushMissionBehavior = function(self, missionType, tx, ty)
                    if missionType == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    elseif missionType == MissionTypes.MISSION_MOVE_TO then
                        enemy.damage = enemy.damage + 35
                        self.damage = self.damage + 18
                        self.outOfAttacks = true
                        self.moves = 0
                    end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 901)

            -- Enemy enters range -> primary air strike via PushMission(MISSION_MOVE_TO, 6, 2)
            GameEvents.UnitSetXY.Fire(1, 910, 6, 2, 1)
            local struckOnce = (enemy.damage == 35) and (jet.damage == 18) and (#jet.rangeStrikeCalls == 0)

            -- Second move in same enemy turn must NOT strike again
            GameEvents.UnitSetXY.Fire(1, 910, 6, 2, 1)
            local stillOnce = (enemy.damage == 35)

            return struckOnce and stillOnce
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenBlockedAirPushMission_WhenAlienMovesIntoRange_ThenFallbackAppliesAirAndCounterDamageXpAndPopup()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local alien = MakeUnit({ id = 920, owner = 21, team = 21, x = 5, y = 2, airDefenseDamage = 16 })
            MakePlot(2, 2, { [0] = true }, {})
            MakePlot(5, 2, { [0] = true }, { alien })

            local jet = MakeUnit({
                id = 902, owner = 0, team = 0, x = 2, y = 2, range = 6,
                domain = DomainTypes.DOMAIN_AIR,
                canStrikeAt = true,
                airCombatDamage = 38,
                pushMissionBehavior = function(self, missionType, tx, ty)
                    if missionType == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    end
                    -- MISSION_MOVE_TO does nothing (simulating engine blocking mission outside active turn)
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 902)
            GameEvents.UnitSetXY.Fire(21, 920, 5, 2, 99)

            return (alien.damage == 38)
                and (jet.damage == 16)
                and (jet.outOfAttacks == true)
                and (jet.moves == 0)
                and (jet.xp == 2)
                and (#PopupLog == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenWoundedJetOrInterceptedTarget_WhenTargetIsUnsafe_ThenJetSkipsUnsafeTargetAndStrikesSafeAlternativeAtTurnEnd()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            -- Target 1: wounded (20 HP) but deadly counter-damage (30 * 1.25 = 38; jet has 45 HP -> 7 < 15 = UNSAFE!)
            local deadlyTarget = MakeUnit({ id = 930, owner = 1, team = 1, x = 4, y = 2, damage = 80, airDefenseDamage = 30 })
            -- Target 2: low counter-damage (10) but protected by visible interceptor -> UNSAFE!
            local guardedTarget = MakeUnit({ id = 931, owner = 1, team = 1, x = 5, y = 2, damage = 70, airDefenseDamage = 10 })
            -- Target 3: healthy (100 HP) and safe (10 * 1.25 = 13; 45 - 13 = 32 >= 15 = SAFE!)
            local safeTarget = MakeUnit({ id = 932, owner = 1, team = 1, x = 6, y = 2, damage = 0, airDefenseDamage = 10 })

            MakePlot(2, 2, { [0] = true }, {})
            MakePlot(4, 2, { [0] = true }, { deadlyTarget })
            MakePlot(5, 2, { [0] = true }, { guardedTarget })
            MakePlot(6, 2, { [0] = true }, { safeTarget })

            local jet = MakeUnit({
                id = 903, owner = 0, team = 0, x = 2, y = 2, range = 6,
                domain = DomainTypes.DOMAIN_AIR,
                damage = 55, -- 45 HP remaining
                canStrikeAt = true,
                interceptorCount = function(self, plot)
                    if plot.x == 5 and plot.y == 2 then return 1 end
                    return 0
                end,
                pushMissionBehavior = function(self, missionType, tx, ty)
                    if missionType == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    elseif missionType == MissionTypes.MISSION_MOVE_TO then
                        self.outOfAttacks = true
                        self.moves = 0
                        if tx == 6 and ty == 2 then safeTarget.damage = safeTarget.damage + 30 end
                        if tx == 4 and ty == 2 then deadlyTarget.damage = 100 end
                        if tx == 5 and ty == 2 then guardedTarget.damage = 100 end
                    end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })
            MakePlayer({ id = 1, team = 1, units = { deadlyTarget, guardedTarget, safeTarget } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 903)
            Events.ActivePlayerTurnEnd.Fire()

            return (deadlyTarget.damage == 80)
                and (guardedTarget.damage == 70)
                and (safeTarget.damage == 30)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirOverwatchEnabled_WhenJetRebasesOrSwitchesToIntercept_ThenAirOverwatchIsCancelled()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local jetRebased = MakeUnit({ id = 940, owner = 0, team = 0, x = 2, y = 2, range = 6, domain = DomainTypes.DOMAIN_AIR })
            local jetIntercept = MakeUnit({ id = 941, owner = 0, team = 0, x = 2, y = 2, range = 6, domain = DomainTypes.DOMAIN_AIR })
            MakePlot(2, 2, { [0] = true }, {})
            MakePlot(9, 9, { [0] = true }, {})
            MakePlayer({ id = 0, team = 0, human = true, units = { jetRebased, jetIntercept } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 940)
            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 941)

            -- Rebase jetRebased to (9, 9)
            jetRebased.x = 9; jetRebased.y = 9
            GameEvents.UnitSetXY.Fire(0, 940, 9, 9, 50)

            -- Switch jetIntercept to Intercept (ACTIVITY_INTERCEPT) and end turn
            jetIntercept.activity = ActivityTypes.ACTIVITY_INTERCEPT
            Events.ActivePlayerTurnEnd.Fire()

            local q1 = { enabled = true }
            local q2 = { enabled = true }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 940, q1)
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 941, q2)

            return (q1.enabled == false) and (q2.enabled == false)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenDeployedUnitPanelAirOverwatchCallbacks_WhenClickedAndHovered_ThenTooltipReflectsLiveToggledState()
    {
        var unitPanelPath = RepoPaths.ModFile("UI", "InGame", "WorldView", "UnitPanel.lua");
        var text = File.ReadAllText(unitPanelPath);
        const string marker = "-- Air Overwatch Toggle Button (SentryOverwatch.lua)";
        var startIdx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0, "Air Overwatch block not found in UnitPanel.lua");
        var endIdx = text.LastIndexOf("OnInfoPaneDirty();", StringComparison.Ordinal);
        Assert.True(endIdx > startIdx);
        var snippet = text.Substring(startIdx, endIdx - startIdx);

        var script = CreateHarness();
        script.DoString(@"
            DirtyCalls = 0
            function OnInfoPaneDirty() DirtyCalls = DirtyCalls + 1 end
            Locale = {
                ConvertTextKey = function(key)
                    local dict = {
                        TXT_KEY_TOW_STATUS_ON = 'ENABLED',
                        TXT_KEY_TOW_STATUS_OFF = 'DISABLED',
                        TXT_KEY_TOW_STATUS_LABEL = 'Status',
                        TXT_KEY_TOW_AIR_TITLE = 'Air Overwatch',
                        TXT_KEY_TOW_AIR_HELP = 'Air help'
                    }
                    return dict[key] or key
                end
            }
            TooltipTexts = { title = '', help = '', hotkey = '', autoSized = false }
            tipControlTable = {
                UnitActionText = { SetText = function(self, s) TooltipTexts.title = s end },
                UnitActionHelp = { SetText = function(self, s) TooltipTexts.help = s end },
                UnitActionHotKey = { SetText = function(self, s) TooltipTexts.hotkey = s end },
                UnitActionMouseover = { DoAutoSize = function(self) TooltipTexts.autoSized = true end }
            }
        ");
        script.DoString(snippet);

        var ok = script.DoString(@"
            MakeTeam(0, {})
            local jet = MakeUnit({ id = 950, owner = 0, team = 0, x = 2, y = 2, range = 6, domain = DomainTypes.DOMAIN_AIR })
            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })

            local fakeControl = {
                GetVoid1 = function() return 0 end,
                GetVoid2 = function() return 950 end
            }

            AirOverwatchTipHandler(fakeControl)
            local showsOff = (string.find(TooltipTexts.help, 'DISABLED', 1, true) ~= nil) and TooltipTexts.autoSized

            OnAirOverwatchButtonClicked(0, 950)
            AirOverwatchTipHandler(fakeControl)
            local showsOn = (string.find(TooltipTexts.help, 'ENABLED', 1, true) ~= nil) and (DirtyCalls >= 1)

            return showsOff and showsOn
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenJetOnCarrierWithAirOverwatch_WhenCarrierMoves_ThenPositionUpdatesAirOverwatchStaysEnabledAndNoCrossContextUiRefreshFires()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local carrier = MakeUnit({ id = 777, owner = 0, team = 0, x = 5, y = 32, domain = DomainTypes.DOMAIN_SEA })
            local jet = MakeUnit({
                id = 960, owner = 0, team = 0, x = 5, y = 32, range = 6,
                domain = DomainTypes.DOMAIN_AIR,
                cargo = true,
                transportUnit = carrier,
                canStrikeAt = true,
                pushMissionBehavior = function(self, missionType, tx, ty)
                    if missionType == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    elseif missionType == MissionTypes.MISSION_MOVE_TO then
                        self.outOfAttacks = true
                        self.moves = 0
                    end
                end
            })
            local enemy = MakeUnit({ id = 961, owner = 1, team = 1, x = 6, y = 28, airDefenseDamage = 10 })
            MakePlot(5, 32, { [0] = true }, {})
            MakePlot(5, 30, { [0] = true }, {})
            MakePlot(6, 28, { [0] = true }, { enemy })

            MakePlayer({ id = 0, team = 0, human = true, units = { carrier, jet } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 960)
            local stateChangesBeforeMove = #AirStateChangedLog

            -- Carrier moves from (5,32) to (5,30), engine emits UnitSetXY for carried jet
            carrier.x = 5; carrier.y = 30
            jet.x = 5; jet.y = 30
            GameEvents.UnitSetXY.Fire(0, 960, 5, 30, 50)

            local q = { enabled = false }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 960, q)
            local stayedEnabled = (q.enabled == true)
            local noUiEventDuringMove = (#AirStateChangedLog == stateChangesBeforeMove)

            -- Enemy enters range of carrier's NEW position -> jet still fires Air Overwatch!
            GameEvents.UnitSetXY.Fire(1, 961, 6, 28, 1)
            local firedFromNewPos = (jet.outOfAttacks == true)

            return stayedEnabled and noUiEventDuringMove and firedFromNewPos
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLandSentryInOverwatch_WhenAttackedByEnemyToAwake_ThenItStillFiresOverwatchAndStaysInOverwatchNextTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local attacker = MakeUnit({ id = 970, owner = 1, team = 1, x = 5, y = 5 })
            local approachingEnemy = MakeUnit({ id = 971, owner = 1, team = 1, x = 6, y = 5 })
            MakePlot(4, 5, { [0] = true }, {})
            MakePlot(5, 5, { [0] = true }, { attacker })
            MakePlot(6, 5, { [0] = true }, { approachingEnemy })

            local ranger = MakeUnit({
                id = 972, owner = 0, team = 0, x = 4, y = 5, range = 2,
                activity = ActivityTypes.ACTIVITY_SENTRY,
                canStrikeAt = function(self, tx, ty) return not self.outOfAttacks end,
                rangeStrikeBehavior = function(self, tx, ty)
                    if tx == 6 and ty == 5 then approachingEnemy.damage = approachingEnemy.damage + 40 end
                    if tx == 5 and ty == 5 then attacker.damage = attacker.damage + 40 end
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { ranger } })
            MakePlayer({ id = 1, team = 1, units = { attacker, approachingEnemy } })

            -- End Turn 1 with no enemy in range yet -> registers ranger in persistent sentries
            Plots['5,5'].units = {}
            Plots['6,5'].units = {}
            Events.ActivePlayerTurnEnd.Fire()

            -- During Enemy Turn 1, enemy attacks ranger -> CivBE C++ SetAutomateType sets ACTIVITY_AWAKE!
            ranger.damage = 25
            ranger.activity = ActivityTypes.ACTIVITY_AWAKE

            -- Another enemy moves into range during the SAME enemy turn -> ranger MUST still fire Overwatch!
            Plots['6,5'].units = { approachingEnemy }
            GameEvents.UnitSetXY.Fire(1, 971, 6, 5, 1)
            local firedDespiteBeingAttacked = (#ranger.rangeStrikeCalls == 1) and (approachingEnemy.damage == 40)

            -- Turn 2 starts: moves reset, engine left it ACTIVITY_AWAKE -> must restore ACTIVITY_SENTRY
            ranger.outOfAttacks = false
            ranger.moves = 2
            ranger.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()
            local restoredToSentry = (ranger.activity == ActivityTypes.ACTIVITY_SENTRY)

            -- Even if something wakes it to ACTIVITY_AWAKE again before Turn 2 end without manual move/attack/hold:
            ranger.activity = ActivityTypes.ACTIVITY_AWAKE
            Events.ActivePlayerTurnEnd.Fire()
            local stillAutoFiredAtTurnEnd = (#ranger.rangeStrikeCalls == 2) and (approachingEnemy.damage == 80)

            return firedDespiteBeingAttacked and restoredToSentry and stillAutoFiredAtTurnEnd
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLandSentryInOverwatch_WhenPlayerManuallyAttacksOrFortifies_ThenPersistentOverwatchIsCancelled()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({ id = 980, owner = 1, team = 1, x = 5, y = 5 })
            MakePlot(4, 5, { [0] = true }, {})
            MakePlot(5, 5, { [0] = true }, {})

            local manualAttacker = MakeUnit({ id = 981, owner = 0, team = 0, x = 4, y = 5, range = 2, activity = ActivityTypes.ACTIVITY_SENTRY, canStrikeAt = true })
            local fortifiedUnit = MakeUnit({ id = 982, owner = 0, team = 0, x = 4, y = 5, range = 2, activity = ActivityTypes.ACTIVITY_SENTRY, canStrikeAt = true })

            MakePlayer({ id = 0, team = 0, human = true, units = { manualAttacker, fortifiedUnit } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            -- Turn 1 end registers both sentries
            Events.ActivePlayerTurnEnd.Fire()

            -- Turn 2: player manually attacks with manualAttacker, and Fortifies (ACTIVITY_HOLD) fortifiedUnit
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()
            manualAttacker.activity = ActivityTypes.ACTIVITY_AWAKE
            manualAttacker.outOfAttacks = true
            manualAttacker.moves = 0
            fortifiedUnit.activity = ActivityTypes.ACTIVITY_HOLD

            Events.ActivePlayerTurnEnd.Fire()

            -- Turn 3: neither unit should be forced back to ACTIVITY_SENTRY
            manualAttacker.outOfAttacks = false; manualAttacker.moves = 2; manualAttacker.activity = ActivityTypes.ACTIVITY_AWAKE
            fortifiedUnit.moves = 2; fortifiedUnit.activity = ActivityTypes.ACTIVITY_HOLD
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            return (manualAttacker.activity == ActivityTypes.ACTIVITY_AWAKE)
                and (fortifiedUnit.activity == ActivityTypes.ACTIVITY_HOLD)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenDeployedUnitPanel_WhenAudited_ThenNoCrossContextAirStateChangedRefreshExistsAndTooltipsAndVividGreenAreWired()
    {
        var unitPanelPath = RepoPaths.ModFile("UI", "InGame", "WorldView", "UnitPanel.lua");
        var text = File.ReadAllText(unitPanelPath);

        Assert.DoesNotContain("SentryOverwatch_AirStateChanged.Add", text);
        Assert.Contains("0xFF20FF20", text);
        Assert.Contains("TXT_KEY_TOW_AIR_STATUS", text);
        Assert.Contains("TXT_KEY_TOW_ALERT_OVERWATCH_HELP", text);
        Assert.Contains("UnitActionButton:SetColor( 0xFFFFFFFF )", text);
    }

    [Fact]
    public void GivenOrbitalUnits_WhenToggleOrbitalOverwatchViaLuaEvents_ThenOnlyInOrbitRangedSatelliteTogglesAndSleeps()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local orbitalLaser = MakeUnit({
                id = 1001, owner = 0, team = 0, x = 10, y = 10, range = 3,
                orbital = true, inOrbit = true, ranged = true,
                activity = ActivityTypes.ACTIVITY_AWAKE, moves = 2
            })
            local unlaunchedLaser = MakeUnit({
                id = 1002, owner = 0, team = 0, x = 10, y = 10, range = 3,
                orbital = true, inOrbit = false, ranged = true, moves = 2
            })
            local solarCollector = MakeUnit({
                id = 1003, owner = 0, team = 0, x = 10, y = 10, range = 0,
                orbital = true, inOrbit = true, ranged = false, moves = 2
            })
            MakePlayer({ id = 0, team = 0, human = true, units = { orbitalLaser, unlaunchedLaser, solarCollector } })

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1001)
            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1002)
            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1003)

            local q1, q2, q3 = { enabled = false }, { enabled = true }, { enabled = true }
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 1001, q1)
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 1002, q2)
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 1003, q3)

            local enabledOnlyLaser = (q1.enabled == true)
                and (orbitalLaser.activity == ActivityTypes.ACTIVITY_SLEEP)
                and (q2.enabled == false)
                and (q3.enabled == false)

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1001)
            local q1Off = { enabled = true }
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 1001, q1Off)

            return enabledOnlyLaser and (q1Off.enabled == false)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenOrbitalLaserInOverwatch_WhenEnemyMovesIntoRangeOrUnderneath_ThenPrimaryRangeStrikeFiresOncePerTurnAndResetsNextTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({ id = 1010, owner = 1, team = 1, x = 10, y = 10 })
            MakePlot(10, 10, { [0] = true }, { enemy })

            local orbitalLaser = MakeUnit({
                id = 1011, owner = 0, team = 0, x = 10, y = 10, range = 3,
                orbital = true, inOrbit = true, ranged = true,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    enemy.damage = enemy.damage + 45
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { orbitalLaser } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1011)

            -- Enemy moves directly underneath the satellite (dist == 0)
            GameEvents.UnitSetXY.Fire(1, 1010, 10, 10, 1)
            local firedFirst = (#orbitalLaser.rangeStrikeCalls == 1) and (enemy.damage == 45)

            -- Second move in same turn must not fire again
            GameEvents.UnitSetXY.Fire(1, 1010, 10, 10, 1)
            local blockedSecond = (#orbitalLaser.rangeStrikeCalls == 1)

            -- Next turn resets attack and shot tracker
            orbitalLaser.outOfAttacks = false
            orbitalLaser.moves = 2
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            GameEvents.UnitSetXY.Fire(1, 1010, 10, 10, 1)
            local firedNextTurn = (#orbitalLaser.rangeStrikeCalls == 2) and (enemy.damage == 90)

            return firedFirst and blockedSecond and firedNextTurn
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenOrbitalLaserInOverwatch_WhenEnemyStandsDirectlyUnderneathAtTurnEnd_ThenOrbitalTurnEndFiresAndDeorbitCleansUpRegistry()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local alienUnderneath = MakeUnit({ id = 1020, owner = 21, team = 21, x = 10, y = 10, damage = 60 })
            local healthyAlien = MakeUnit({ id = 1021, owner = 21, team = 21, x = 12, y = 10, damage = 0 })
            MakePlot(10, 10, { [0] = true }, { alienUnderneath })
            MakePlot(12, 10, { [0] = true }, { healthyAlien })

            local orbitalLaser = MakeUnit({
                id = 1022, owner = 0, team = 0, x = 10, y = 10, range = 3,
                orbital = true, inOrbit = true, ranged = true,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    self.outOfAttacks = true
                    self.moves = 0
                    if tx == 10 and ty == 10 then
                        alienUnderneath.damage = 100
                        alienUnderneath.dead = true
                    end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { orbitalLaser } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alienUnderneath, healthyAlien } })

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1022)
            Events.ActivePlayerTurnEnd.Fire()

            local hitUnderneath = (#orbitalLaser.rangeStrikeCalls == 1)
                and (orbitalLaser.rangeStrikeCalls[1].x == 10)
                and (orbitalLaser.rangeStrikeCalls[1].y == 10)
                and (alienUnderneath.dead == true)

            -- Simulate deorbit (inOrbit becomes false) -> next turn start cleans registry
            orbitalLaser.inOrbit = false
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            local q = { enabled = true }
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 1022, q)

            return hitUnderneath and (q.enabled == false)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenDeployedUnitPanelOrbitalCallbacks_WhenClickedHoveredAndAudited_ThenTooltipStatusAndFilterAreWiredCleanly()
    {
        var unitPanelPath = RepoPaths.ModFile("UI", "InGame", "WorldView", "UnitPanel.lua");
        var text = File.ReadAllText(unitPanelPath);

        Assert.Contains("TXT_KEY_TOW_ORBITAL_STATUS", text);
        Assert.Contains("unit:IsOrbitalUnit() and unit:IsInOrbit() and unit:IsRanged()", text);

        const string marker = "-- Air Overwatch Toggle Button (SentryOverwatch.lua)";
        var startIdx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0);
        var endIdx = text.LastIndexOf("OnInfoPaneDirty();", StringComparison.Ordinal);
        Assert.True(endIdx > startIdx);
        var snippet = text.Substring(startIdx, endIdx - startIdx);

        var script = CreateHarness();
        script.DoString(@"
            DirtyCalls = 0
            function OnInfoPaneDirty() DirtyCalls = DirtyCalls + 1 end
            Locale = {
                ConvertTextKey = function(key)
                    local dict = {
                        TXT_KEY_TOW_STATUS_ON = 'ENABLED',
                        TXT_KEY_TOW_STATUS_OFF = 'DISABLED',
                        TXT_KEY_TOW_STATUS_LABEL = 'Status',
                        TXT_KEY_TOW_AIR_TITLE = 'Air Overwatch',
                        TXT_KEY_TOW_AIR_HELP = 'Air help',
                        TXT_KEY_TOW_ORBITAL_TITLE = 'Orbital Overwatch',
                        TXT_KEY_TOW_ORBITAL_HELP = 'Orbital help'
                    }
                    return dict[key] or key
                end
            }
            TooltipTexts = { title = '', help = '', hotkey = '', autoSized = false }
            tipControlTable = {
                UnitActionText = { SetText = function(self, s) TooltipTexts.title = s end },
                UnitActionHelp = { SetText = function(self, s) TooltipTexts.help = s end },
                UnitActionHotKey = { SetText = function(self, s) TooltipTexts.hotkey = s end },
                UnitActionMouseover = { DoAutoSize = function(self) TooltipTexts.autoSized = true end }
            }
        ");
        script.DoString(snippet);

        var ok = script.DoString(@"
            MakeTeam(0, {})
            local laser = MakeUnit({ id = 1030, owner = 0, team = 0, x = 5, y = 5, range = 3, orbital = true, inOrbit = true, ranged = true })
            MakePlayer({ id = 0, team = 0, human = true, units = { laser } })

            local fakeControl = {
                GetVoid1 = function() return 0 end,
                GetVoid2 = function() return 1030 end
            }

            OrbitalOverwatchTipHandler(fakeControl)
            local showsOff = (string.find(TooltipTexts.help, 'DISABLED', 1, true) ~= nil) and TooltipTexts.autoSized

            OnOrbitalOverwatchButtonClicked(0, 1030)
            OrbitalOverwatchTipHandler(fakeControl)
            local showsOn = (string.find(TooltipTexts.help, 'ENABLED', 1, true) ~= nil) and (DirtyCalls >= 1)

            return showsOff and showsOn
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirOverwatchSafetyCheckThrowsInCppApi_WhenEnemyEntersRange_ThenPcallGuardsErrorAndAirOverwatchStillFiresCleanly()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({
                id = 1101, owner = 1, team = 1, x = 12, y = 10,
                airDefenseDamage = function() error('Simulated C++ error in GetAirStrikeDefenseDamage') end
            })
            MakePlot(10, 10, { [0] = true }, {})
            MakePlot(12, 10, { [0] = true }, { enemy })

            local jet = MakeUnit({
                id = 1102, owner = 0, team = 0, x = 10, y = 10, range = 6,
                domain = DomainTypes.DOMAIN_AIR, canStrikeAt = true,
                interceptorCount = function() error('Simulated C++ error in GetInterceptorCount') end,
                pushMissionBehavior = function(self, m, tx, ty)
                    if m == MissionTypes.MISSION_MOVE_TO then
                        enemy.damage = enemy.damage + 35
                        self.outOfAttacks = true
                        self.moves = 0
                    elseif m == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 1102)
            GameEvents.UnitSetXY.Fire(1, 1101, 12, 10, 1)

            -- Must NOT crash; guarded safety check lets primary air strike fire!
            return (enemy.damage == 35) and (jet.outOfAttacks == true)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirAndOrbitalOverwatchUnitsWhereSleepIsRejected_WhenEnabledOrRestored_ThenFallbackToSkipPreventsWaitingForOrders()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local jet = MakeUnit({
                id = 1110, owner = 0, team = 0, x = 5, y = 5, range = 6,
                domain = DomainTypes.DOMAIN_AIR, moves = 2, rejectSleepMission = true
            })
            local laser = MakeUnit({
                id = 1111, owner = 0, team = 0, x = 8, y = 8, range = 3,
                orbital = true, inOrbit = true, ranged = true, moves = 2, rejectSleepMission = true
            })
            MakePlayer({ id = 0, team = 0, human = true, units = { jet, laser } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 1110)
            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1111)
            local clearedOnToggle = (jet.moves == 0) and (laser.moves == 0)

            -- Next turn: moves reset to 2 and awake -> PlayerDoTurn fallback skips both
            jet.moves = 2; jet.activity = ActivityTypes.ACTIVITY_AWAKE
            laser.moves = 2; laser.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            local clearedOnTurnStart = (jet.moves == 0) and (laser.moves == 0)

            return clearedOnToggle and clearedOnTurnStart
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirOverwatchOnMovingCarrierWithMultipleEnemies_WhenCarrierMovesAndEnemiesEnterRange_ThenAirUpdatesPositionPicksLowestHpAndAvoidsInterceptors()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local carrier = MakeUnit({ id = 1120, owner = 0, team = 0, x = 10, y = 10, domain = DomainTypes.DOMAIN_SEA })
            local guardedWeak = MakeUnit({ id = 1121, owner = 1, team = 1, x = 14, y = 10, damage = 80, airDefenseDamage = 10 })
            local safeDamaged = MakeUnit({ id = 1122, owner = 1, team = 1, x = 15, y = 10, damage = 50, airDefenseDamage = 10 })
            local safeHealthy = MakeUnit({ id = 1123, owner = 1, team = 1, x = 13, y = 10, damage = 0, airDefenseDamage = 10 })

            MakePlot(10, 10, { [0] = true }, { carrier })
            MakePlot(12, 10, { [0] = true }, {})
            MakePlot(14, 10, { [0] = true }, { guardedWeak })
            MakePlot(15, 10, { [0] = true }, { safeDamaged })
            MakePlot(13, 10, { [0] = true }, { safeHealthy })

            local jet = MakeUnit({
                id = 1124, owner = 0, team = 0, x = 10, y = 10, range = 6,
                domain = DomainTypes.DOMAIN_AIR, cargo = true, transportUnit = carrier,
                canStrikeAt = function(self, tx, ty) return Map.PlotDistance(self.x, self.y, tx, ty) <= self.range end,
                interceptorCount = function(self, plot, defender)
                    return (defender:GetID() == 1121) and 1 or 0
                end,
                pushMissionBehavior = function(self, m, tx, ty)
                    if m == MissionTypes.MISSION_MOVE_TO then
                        if tx == 15 and ty == 10 then
                            safeDamaged.damage = safeDamaged.damage + 40
                            self.outOfAttacks = true
                            self.moves = 0
                        end
                    elseif m == MissionTypes.MISSION_SLEEP then
                        self.activity = ActivityTypes.ACTIVITY_SLEEP
                    end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { carrier, jet } })
            MakePlayer({ id = 1, team = 1, units = { guardedWeak, safeDamaged, safeHealthy } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 1124)

            -- Carrier moves (10,10)->(12,10) bringing jet along -> jet MUST keep Air Overwatch at (12,10)
            carrier.x = 12; carrier.y = 10
            jet.x = 12; jet.y = 10
            GameEvents.UnitSetXY.Fire(0, 1124, 12, 10, 1)

            local q = { enabled = false }
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 1124, q)

            -- Turn end: skips guardedWeak (has interceptor!), skips safeHealthy (higher HP), strikes safeDamaged (15,10)!
            Events.ActivePlayerTurnEnd.Fire()

            return (q.enabled == true) and (safeDamaged.damage == 90) and (guardedWeak.damage == 80) and (safeHealthy.damage == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAirOverwatchPrimaryAirStrikeFails_WhenEnemyMovesIntoRange_ThenFallbackAirStrikeDealsDamageAndTakesCounterDamageOncePerTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })

            local enemy = MakeUnit({ id = 1130, owner = 1, team = 1, x = 13, y = 10, airDefenseDamage = 12 })
            MakePlot(10, 10, { [0] = true }, {})
            MakePlot(13, 10, { [0] = true }, { enemy })

            local jet = MakeUnit({
                id = 1131, owner = 0, team = 0, x = 10, y = 10, range = 6,
                domain = DomainTypes.DOMAIN_AIR, canStrikeAt = true,
                airCombatDamage = 38,
                pushMissionBehavior = function(self, m)
                    if m == MissionTypes.MISSION_SLEEP then self.activity = ActivityTypes.ACTIVITY_SLEEP end
                    -- MISSION_MOVE_TO intentionally does nothing -> triggers fallback!
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { jet } })
            MakePlayer({ id = 1, team = 1, units = { enemy } })

            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 1131)
            GameEvents.UnitSetXY.Fire(1, 1130, 13, 10, 1)

            local afterShot1 = (enemy.damage == 38) and (jet.damage == 12) and (jet.outOfAttacks == true) and (jet.moves == 0)

            -- Second move in same turn must not double fire
            GameEvents.UnitSetXY.Fire(1, 1130, 13, 10, 1)
            local noDouble = (enemy.damage == 38) and (jet.damage == 12)

            return afterShot1 and noDouble
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenOrbitalPlanetCarverAndRocktopusInOrbit_WhenEnemiesMoveAcrossTurns_ThenEachRespectsRangeModelAAndTurnEndPriority()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local weakAlien = MakeUnit({ id = 1140, owner = 21, team = 21, x = 22, y = 20, damage = 70 })
            local fullAlien = MakeUnit({ id = 1141, owner = 21, team = 21, x = 21, y = 20, damage = 0 })
            local farAlien  = MakeUnit({ id = 1142, owner = 21, team = 21, x = 25, y = 20, damage = 90 })
            MakePlot(20, 20, { [0] = true }, {})
            MakePlot(21, 20, { [0] = true }, { fullAlien })
            MakePlot(22, 20, { [0] = true }, { weakAlien })
            MakePlot(25, 20, { [0] = true }, { farAlien })

            local carver = MakeUnit({
                id = 1143, owner = 0, team = 0, x = 20, y = 20, range = 2,
                orbital = true, inOrbit = true, ranged = true,
                canStrikeAt = function(self, tx, ty) return Map.PlotDistance(self.x, self.y, tx, ty) <= self.range end,
                rangeStrikeBehavior = function(self, tx, ty)
                    self.outOfAttacks = true; self.moves = 0
                    if tx == 22 and ty == 20 then weakAlien.damage = 100; weakAlien.dead = true end
                    if tx == 21 and ty == 20 then fullAlien.damage = fullAlien.damage + 60 end
                end
            })

            MakePlayer({ id = 0, team = 0, human = true, units = { carver } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { weakAlien, fullAlien, farAlien } })

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1143)

            -- farAlien (dist 5) is outside range 2 -> must NOT fire
            GameEvents.UnitSetXY.Fire(21, 1142, 25, 20, 1)
            local ignoredOutOfRange = (#carver.rangeStrikeCalls == 0)

            -- Turn end: ignores farAlien (out of range), picks weakAlien (30 HP) over fullAlien (100 HP)
            Events.ActivePlayerTurnEnd.Fire()
            local killedWeak = (#carver.rangeStrikeCalls == 1) and (weakAlien.dead == true) and (fullAlien.damage == 0)

            -- Next turn: carver resets, stays asleep, then hits remaining fullAlien at Turn End
            carver.outOfAttacks = false; carver.moves = 2; carver.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)
            local stayedAsleep = (carver.activity == ActivityTypes.ACTIVITY_SLEEP)
            Events.ActivePlayerTurnEnd.Fire()
            local hitRemaining = (#carver.rangeStrikeCalls == 2) and (fullAlien.damage == 60)

            return ignoredOutOfRange and killedWeak and stayedAsleep and hitRemaining
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenOrbitalOverwatchUnit_WhenMultipleTurnsPassWithNoTargetsThenTargetEntersUnderneath_ThenOrbitalStaysAsleepAndFiresImmediately()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local alien = MakeUnit({ id = 1150, owner = 21, team = 21, x = 30, y = 30 })
            MakePlot(30, 30, { [0] = true }, {})

            local rocktopus = MakeUnit({
                id = 1151, owner = 0, team = 0, x = 30, y = 30, range = 2,
                orbital = true, inOrbit = true, ranged = true,
                canStrikeAt = true,
                rangeStrikeBehavior = function(self, tx, ty)
                    alien.damage = alien.damage + 55
                    self.outOfAttacks = true
                    self.moves = 0
                end
            })
            MakePlayer({ id = 0, team = 0, human = true, units = { rocktopus } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 1151)

            -- 3 quiet turns pass: unit must remain registered and asleep every turn
            for _ = 1, 3 do
                Events.ActivePlayerTurnEnd.Fire()
                rocktopus.moves = 2; rocktopus.outOfAttacks = false; rocktopus.activity = ActivityTypes.ACTIVITY_AWAKE
                GameEvents.PlayerDoTurn.Fire(0)
                Events.ActivePlayerTurnStart.Fire()
                if rocktopus.activity ~= ActivityTypes.ACTIVITY_SLEEP then return false end
            end

            -- Turn 4: alien moves directly beneath Rocktopus (dist == 0) -> fires reactively!
            Plots['30,30'].units = { alien }
            GameEvents.UnitSetXY.Fire(21, 1150, 30, 30, 1)

            return (#rocktopus.rangeStrikeCalls == 1) and (alien.damage == 55)
        ");
        Assert.True(ok.Boolean);
    }
}
