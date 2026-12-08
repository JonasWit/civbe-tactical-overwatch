using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// In-process BDD tests exercising AutoHunt.lua across the fake CivBE runtime boundary.
/// </summary>
public sealed class AutoHuntBddTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoHuntCore.lua");

    private static readonly string AdapterLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoHunt.lua");

    private const string FakeCivBeHarnessLua = @"
        MissionTypes = {
            MISSION_MOVE_TO = 1,
            MISSION_SLEEP = 2,
            MISSION_HEAL = 3,
            MISSION_SKIP = 4,
            MISSION_SET_UP_FOR_RANGED_ATTACK = 5,
            MISSION_PILLAGE = 6,
            MISSION_ALERT = 10,
            MISSION_RANGE_ATTACK = 20
        }
        ActivityTypes = {
            ACTIVITY_AWAKE = 0,
            ACTIVITY_HOLD = 1,
            ACTIVITY_SLEEP = 2,
            ACTIVITY_HEAL = 3,
            ACTIVITY_SENTRY = 4,
            ACTIVITY_INTERCEPT = 5,
            ACTIVITY_MISSION = 6
        }
        DomainTypes = {
            DOMAIN_SEA = 0,
            DOMAIN_AIR = 1,
            DOMAIN_LAND = 2,
            DOMAIN_IMMOBILE = 3,
            DOMAIN_HOVER = 4
        }
        GameDefines = { MAX_MAJOR_CIVS = 8, MOVE_DENOMINATOR = 60 }
        local techsList = {
            { ID = 1, Type = 'TECH_PLANETARY_SURVEY', AllowsEmbarking = true }
        }
        local techsTable = {}
        for _, t in ipairs(techsList) do techsTable[t.ID] = t end
        setmetatable(techsTable, {
            __metatable = 'protected',
            __call = function()
                local i = 0
                return function() i = i + 1; return techsList[i] end
            end
        })
        GameInfo = {
            Improvements = {
                [10] = { Type = 'IMPROVEMENT_ALIEN_NEST', AlienNest = true },
                [11] = { Type = 'IMPROVEMENT_ALIEN_NEST_OCEAN', AlienNest = true, Water = true }
            },
            Technologies = techsTable
        }

        local function makeEvent()
            local listeners = {}
            return {
                Add = function(fn) table.insert(listeners, fn) end,
                Fire = function(...)
                    for _, fn in ipairs(listeners) do fn(...) end
                end
            }
        end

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

        GameEvents = {
            UnitSetXY = makeEvent(),
            PlayerDoTurn = makeEvent()
        }
        Events = {
            ActivePlayerTurnStart = makeEvent(),
            ActivePlayerTurnEnd = makeEvent()
        }
        LuaEvents = {
            AutoHunt_ToggleMode = makeLuaEvent(),
            AutoHunt_QueryMode = makeLuaEvent()
        }
        Game = {
            GetActivePlayer = function() return 0 end,
            GetActiveTeam = function() return 0 end
        }
        PrintLog = {}
        function print(msg) table.insert(PrintLog, tostring(msg)) end

        Teams = {}
        Players = {}
        Plots = {}
        PlotList = {}

        Map = {
            GetNumPlots = function() return #PlotList end,
            GetPlotByIndex = function(idx) return PlotList[idx + 1] end,
            GetPlot = function(x, y) return Plots[x .. ',' .. y] end,
            GetPlotXY = function(bx, by, dx, dy) return Plots[(bx + dx) .. ',' .. (by + dy)] end,
            PlotDistance = function(x1, y1, x2, y2)
                return math.max(math.abs(x1 - x2), math.abs(y1 - y2))
            end
        }

        function MakePlot(opts)
            local p = {
                x = opts.x, y = opts.y,
                owner = opts.owner or -1,
                water = opts.water or false,
                impassable = opts.impassable or false,
                improvement = opts.improvement or -1,
                area = opts.area or 1,
                revealed = opts.revealed or { [0] = true },
                visible = opts.visible or { [0] = true },
                units = opts.units or {},
                city = opts.city,
                GetX = function(self) return self.x end,
                GetY = function(self) return self.y end,
                GetOwner = function(self) return self.owner end,
                IsWater = function(self) return self.water end,
                IsImpassable = function(self) return self.impassable end,
                GetImprovementType = function(self) return self.improvement end,
                HasAlienNest = function(self)
                    local imp = GameInfo.Improvements[self.improvement]
                    return imp ~= nil and (imp.AlienNest == true or imp.AlienNest == 1)
                end,
                GetArea = function(self) return self.area end,
                IsRevealed = function(self, teamID) return self.revealed[teamID] == true end,
                IsVisible = function(self, teamID) return self.visible[teamID] == true end,
                GetNumUnits = function(self) return #self.units end,
                GetUnit = function(self, idx) return self.units[idx + 1] end,
                IsCity = function(self) return self.city ~= nil end,
                GetPlotCity = function(self) return self.city end
            }
            Plots[opts.x .. ',' .. opts.y] = p
            table.insert(PlotList, p)
            return p
        end

        function MakeTeam(id, warWith, openBordersTo, techs)
            local t = {
                id = id,
                warWith = warWith or {},
                openBordersTo = openBordersTo or {},
                techs = techs or {},
                IsAtWar = function(self, otherID) return self.warWith[otherID] == true end,
                IsAllowsOpenBordersToTeam = function(self, otherID) return self.openBordersTo[otherID] == true end,
                IsHasTech = function(self, techID) return self.techs[techID] == true end
            }
            Teams[id] = t
            return t
        end

        function MakeCity(opts)
            return {
                id = opts.id, x = opts.x, y = opts.y,
                coastal = opts.coastal or false,
                GetID = function(self) return self.id end,
                GetX = function(self) return self.x end,
                GetY = function(self) return self.y end,
                IsCoastal = function(self) return self.coastal end,
                Plot = function(self) return Plots[self.x .. ',' .. self.y] end
            }
        end

        function MakeUnit(opts)
            local u = {
                id = opts.id, owner = opts.owner, team = opts.team or opts.owner,
                x = opts.x or 0, y = opts.y or 0,
                name = opts.name or ('Unit_' .. tostring(opts.id)),
                domain = opts.domain or DomainTypes.DOMAIN_LAND,
                ranged = opts.ranged or false,
                range = opts.range or (opts.ranged and 2 or 0),
                combatUnit = (opts.combatUnit ~= false),
                orbital = opts.orbital or false,
                inOrbit = opts.inOrbit or false,
                canEmbark = opts.canEmbark or false,
                maxHP = opts.maxHP or 100,
                damage = opts.damage or 0,
                dead = opts.dead or false,
                delayedDeath = opts.delayedDeath or false,
                outOfAttacks = opts.outOfAttacks or false,
                moves = opts.moves or 120,
                maxMoves = opts.maxMoves or 120,
                activity = opts.activity or ActivityTypes.ACTIVITY_AWAKE,
                attackStrength = opts.attackStrength or 20,
                defenseStrength = opts.defenseStrength or 20,
                rangedDamage = opts.rangedDamage or 30,
                canStrikeAt = opts.canStrikeAt,
                pushMissionCalls = {},
                popMissionCalls = 0,
                finishMovesCalls = 0,
                rangeStrikeCalls = {},
                moveBlocked = opts.moveBlocked or false,
                blockFarMovesOnly = opts.blockFarMovesOnly or false,
                moveCostPerTile = opts.moveCostPerTile,
                rejectSleepMission = opts.rejectSleepMission or false,
                rejectSkipMission = opts.rejectSkipMission or false,
                mustSetUp = opts.mustSetUp or false,
                isSetUp = opts.isSetUp or false,
                moveLeavesQueuedMission = opts.moveLeavesQueuedMission or false,
                rangedKeepsMoves = opts.rangedKeepsMoves or false,
                embarked = opts.embarked or false,
                GetID = function(self) return self.id end,
                GetOwner = function(self) return self.owner end,
                GetTeam = function(self) return self.team end,
                GetX = function(self) return self.x end,
                GetY = function(self) return self.y end,
                GetPlot = function(self) return Plots[self.x .. ',' .. self.y] end,
                GetName = function(self) return self.name end,
                GetDomainType = function(self) return self.domain end,
                IsRanged = function(self) return self.ranged end,
                IsMustSetUpToRangedAttack = function(self) return self.mustSetUp end,
                IsSetUpForRangedAttack = function(self) return self.isSetUp end,
                CanSetUpForRangedAttack = function(self) return self.mustSetUp and (not self.isSetUp) and self.moves > 0 end,
                Range = function(self) return self.range end,
                IsCombatUnit = function(self) return self.combatUnit end,
                IsOrbitalUnit = function(self) return self.orbital end,
                IsInOrbit = function(self) return self.inOrbit end,
                IsEmbarked = function(self) return self.embarked end,
                CanEmbark = function(self, plot)
                    if plot == nil then
                        error('Instance does not exist.')
                    end
                    return self.canEmbark
                end,
                GetMaxHitPoints = function(self) return self.maxHP end,
                GetDamage = function(self) return self.damage end,
                GetCurrHitPoints = function(self) return math.max(0, self.maxHP - self.damage) end,
                IsHurt = function(self) return self.damage > 0 end,
                IsDead = function(self) return self.dead end,
                IsDelayedDeath = function(self) return self.delayedDeath end,
                IsOutOfAttacks = function(self) return self.outOfAttacks end,
                GetMoves = function(self) return self.moves end,
                MovesLeft = function(self) return self.moves end,
                MaxMoves = function(self) return self.maxMoves end,
                GetActivityType = function(self) return self.activity end,
                GetMaxAttackStrength = function(self) return self.attackStrength end,
                GetMaxDefenseStrength = function(self) return self.defenseStrength end,
                GetCombatDamage = function(self, myStr, theirStr)
                    -- Simplified deterministic Civ formula for tests
                    return math.floor(30 * (myStr / math.max(1, theirStr)))
                end,
                GetRangeCombatDamageVsUnit = function(self, defender) return self.rangedDamage end,
                CanRangeStrikeAt = function(self, tx, ty)
                    if type(self.canStrikeAt) == 'function' then return self.canStrikeAt(self, tx, ty) end
                    if self.mustSetUp and not self.isSetUp then return false end
                    return self.ranged and (not self.outOfAttacks) and (self.moves > 0) and Map.PlotDistance(self.x, self.y, tx, ty) <= self.range
                end,
                FinishMoves = function(self)
                    self.finishMovesCalls = self.finishMovesCalls + 1
                    self.moves = 0
                end,
                RangeStrike = function(self, tx, ty)
                    table.insert(self.rangeStrikeCalls, { x = tx, y = ty })
                    self.outOfAttacks = true
                    if not self.rangedKeepsMoves then
                        self.moves = 0
                    end
                end,
                PopMission = function(self)
                    self.popMissionCalls = self.popMissionCalls + 1
                    if self.activity == ActivityTypes.ACTIVITY_MISSION then
                        self.activity = ActivityTypes.ACTIVITY_AWAKE
                    end
                end,
                PushMission = function(self, missionType, tx, ty)
                    table.insert(self.pushMissionCalls, { mission = missionType, x = tx, y = ty })
                    if missionType == MissionTypes.MISSION_SLEEP then
                        if not self.rejectSleepMission then
                            self.activity = ActivityTypes.ACTIVITY_SLEEP
                        end
                    elseif missionType == MissionTypes.MISSION_SKIP then
                        if not self.rejectSkipMission then
                            self.moves = 0
                        end
                    elseif missionType == MissionTypes.MISSION_SET_UP_FOR_RANGED_ATTACK then
                        if self.mustSetUp and not self.isSetUp and self.moves > 0 then
                            self.isSetUp = true
                            self.moves = math.max(0, self.moves - 60)
                        end
                    elseif missionType == MissionTypes.MISSION_PILLAGE then
                        local curPlot = self:GetPlot()
                        if curPlot ~= nil and curPlot:HasAlienNest() and self.moves > 0 then
                            curPlot.improvement = -1
                            self.moves = math.max(0, self.moves - 60)
                        end
                    elseif missionType == MissionTypes.MISSION_HEAL then
                        self.activity = ActivityTypes.ACTIVITY_HEAL
                    elseif missionType == MissionTypes.MISSION_MOVE_TO then
                        local dist = Map.PlotDistance(self.x, self.y, tx, ty)
                        local isBlocked = self.moveBlocked or (self.blockFarMovesOnly and dist > 1)
                        if not isBlocked then
                            self.x = tx
                            self.y = ty
                            self.isSetUp = false
                            if self.moveCostPerTile ~= nil then
                                self.moves = math.max(0, self.moves - (dist * self.moveCostPerTile))
                            else
                                self.moves = 0
                            end
                            if self.moveLeavesQueuedMission then
                                self.activity = ActivityTypes.ACTIVITY_MISSION
                            end
                        end
                    end
                end
            }
            return u
        end

        function MakePlayer(opts)
            local units = opts.units or {}
            local unitMap = {}
            for _, u in ipairs(units) do unitMap[u.id] = u end
            local cities = opts.cities or {}
            local p = {
                id = opts.id, team = opts.team or opts.id,
                alive = opts.alive ~= false,
                alien = opts.alien or false,
                units = units, cities = cities,
                capital = opts.capital or cities[1],
                IsAlive = function(self) return self.alive end,
                IsAlien = function(self) return self.alien end,
                GetTeam = function(self) return self.team end,
                GetUnitByID = function(self, id) return unitMap[id] end,
                GetCapitalCity = function(self) return self.capital end,
                Units = function(self)
                    local i = 0
                    return function() i = i + 1; return self.units[i] end
                end,
                Cities = function(self)
                    local i = 0
                    return function() i = i + 1; return self.cities[i] end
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
            if (name == "AutoHuntCore")
            {
                script.DoString(File.ReadAllText(CoreLuaPath));
            }
        });
        script.DoString(File.ReadAllText(AdapterLuaPath));
        return script;
    }

    [Fact]
    public void GivenRangedUnitInExterminationMode_WhenAlienInRangeAndEmptyNestNearby_ThenRangedFiresAtAlienAndEntersEmptyNest()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 5, y = 5 })
            local nestPlot = MakePlot({ x = 6, y = 5, improvement = 10 }) -- empty IMPROVEMENT_ALIEN_NEST
            local alien = MakeUnit({ id = 300, owner = 21, team = 21, x = 7, y = 5, attackStrength = 10, defenseStrength = 10 })
            MakePlot({ x = 7, y = 5, units = { alien } })

            local ranger = MakeUnit({ id = 100, owner = 0, team = 0, x = 5, y = 5, ranged = true, range = 2, rangedDamage = 40 })
            MakePlayer({ id = 0, team = 0, units = { ranger }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            -- Enable Extermination mode -> immediately enters adjacent empty Alien Nest (6,5) to destroy it!
            LuaEvents.AutoHunt_ToggleMode(0, 100, 'HUNT_ALIENS')
            local clearedNest = (#ranger.pushMissionCalls >= 1)
                and (ranger.pushMissionCalls[1].mission == MissionTypes.MISSION_MOVE_TO)
                and (ranger.pushMissionCalls[1].x == 6 and ranger.pushMissionCalls[1].y == 5)

            -- Next turn: nest is now destroyed (-1), alien still at (7,5) -> ranger shoots RANGED (RangeStrike), NOT melee!
            nestPlot.improvement = -1
            ranger.x = 6; ranger.y = 5
            ranger.moves = 120; ranger.outOfAttacks = false
            GameEvents.PlayerDoTurn.Fire(0)
            Events.ActivePlayerTurnStart.Fire()

            local shotRanged = (#ranger.rangeStrikeCalls == 1)
                and (ranger.rangeStrikeCalls[1].x == 7 and ranger.rangeStrikeCalls[1].y == 5)

            return clearedNest and shotRanged
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenMeleeUnitInExterminationMode_WhenOnlyUnwinnableBossAlienVisible_ThenUnitRetreatsToNearestFriendlyCityInsteadOfCapital()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local capital = MakeCity({ id = 1, x = 0, y = 0 })
            local nearbyCity = MakeCity({ id = 2, x = 10, y = 10 })
            MakePlot({ x = 0, y = 0, owner = 0, city = capital })
            MakePlot({ x = 10, y = 10, owner = 0, city = nearbyCity })
            MakePlot({ x = 12, y = 10 })

            local bossWorm = MakeUnit({ id = 400, owner = 21, team = 21, x = 13, y = 10, attackStrength = 80, defenseStrength = 80 })
            MakePlot({ x = 13, y = 10, units = { bossWorm } })

            local soldier = MakeUnit({ id = 101, owner = 0, team = 0, x = 12, y = 10, ranged = false, attackStrength = 10, defenseStrength = 10 })
            MakePlayer({ id = 0, team = 0, units = { soldier }, cities = { capital, nearbyCity }, capital = capital })
            MakePlayer({ id = 21, team = 21, alien = true, units = { bossWorm } })

            LuaEvents.AutoHunt_ToggleMode(0, 101, 'HUNT_ALIENS')

            -- Must retreat to nearbyCity (10,10), NOT capital (0,0), and NOT attack bossWorm (13,10)!
            return (#soldier.pushMissionCalls >= 1)
                and (soldier.pushMissionCalls[1].mission == MissionTypes.MISSION_MOVE_TO)
                and (soldier.pushMissionCalls[1].x == 10 and soldier.pushMissionCalls[1].y == 10)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenWarAutoAttackMode_WhenEnabled_ThenItCancelsExterminationIgnoresAliensAndNeutralsAndAttacksWarEnemy()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, { [1] = true })
            MakeTeam(1, { [0] = true })
            MakeTeam(2, {})
            MakeTeam(21, {})

            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 5, y = 5 })

            local warEnemy = MakeUnit({ id = 501, owner = 1, team = 1, x = 6, y = 5, attackStrength = 10, defenseStrength = 10 })
            local neutralEnemy = MakeUnit({ id = 502, owner = 2, team = 2, x = 5, y = 6, attackStrength = 5, defenseStrength = 5 })
            local alien = MakeUnit({ id = 503, owner = 21, team = 21, x = 4, y = 5, attackStrength = 5, defenseStrength = 5 })

            MakePlot({ x = 6, y = 5, units = { warEnemy } })
            MakePlot({ x = 5, y = 6, owner = 2, units = { neutralEnemy } })
            MakePlot({ x = 4, y = 5, units = { alien } })

            local marine = MakeUnit({ id = 102, owner = 0, team = 0, x = 5, y = 5, ranged = false, attackStrength = 30, defenseStrength = 30 })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })
            MakePlayer({ id = 1, team = 1, units = { warEnemy } })
            MakePlayer({ id = 2, team = 2, units = { neutralEnemy } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            -- Enable HUNT_ALIENS then switch to HUNT_WAR (mutually exclusive)
            marine.moves = 0
            LuaEvents.AutoHunt_ToggleMode(0, 102, 'HUNT_ALIENS')
            marine.moves = 120
            LuaEvents.AutoHunt_ToggleMode(0, 102, 'HUNT_WAR')

            local q = { mode = 'NONE' }
            LuaEvents.AutoHunt_QueryMode(0, 102, q)

            local targetedWarEnemy = (#marine.pushMissionCalls >= 1)
                and (marine.pushMissionCalls[1].mission == MissionTypes.MISSION_MOVE_TO)
                and (marine.pushMissionCalls[1].x == 6 and marine.pushMissionCalls[1].y == 5)

            -- Manual player move cancels mode
            GameEvents.UnitSetXY.Fire(0, 102, 5, 4, 1)
            local qAfterManual = { mode = 'HUNT_WAR' }
            LuaEvents.AutoHunt_QueryMode(0, 102, qAfterManual)

            return (q.mode == 'HUNT_WAR') and targetedWarEnemy and (qAfterManual.mode == 'NONE')
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenDeployedUnitPanelAutoHuntCallbacks_WhenClickedHoveredAndAudited_ThenBothButtonsStatusAndTooltipsWork()
    {
        var unitPanelPath = RepoPaths.ModFile("UI", "InGame", "WorldView", "UnitPanel.lua");
        var text = File.ReadAllText(unitPanelPath);

        Assert.Contains("TXT_KEY_TOW_EXTERMINATION_STATUS", text);
        Assert.Contains("TXT_KEY_TOW_WAR_HUNT_STATUS", text);
        Assert.Contains("OnAutoHuntButtonClicked", text);

        const string marker = "-- Auto-Hunt Toggle Buttons (AutoHunt.lua)";
        var startIdx = text.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0, "Auto-Hunt callback block not found in UnitPanel.lua");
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
                        TXT_KEY_TOW_EXTERMINATION_TITLE = 'Extermination',
                        TXT_KEY_TOW_EXTERMINATION_HELP = 'Hunts Aliens',
                        TXT_KEY_TOW_WAR_HUNT_TITLE = 'Auto-Attack (War)',
                        TXT_KEY_TOW_WAR_HUNT_HELP = 'Hunts war enemies'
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
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            local marine = MakeUnit({ id = 200, owner = 0, team = 0, x = 0, y = 0, moves = 0 })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            local extermCtrl = { GetVoid1 = function() return 200 end, GetVoid2 = function() return 1 end }
            local warCtrl = { GetVoid1 = function() return 200 end, GetVoid2 = function() return 2 end }

            AutoHuntTipHandler(extermCtrl)
            local extermOff = (string.find(TooltipTexts.title, 'Extermination', 1, true) ~= nil)
                and (string.find(TooltipTexts.help, 'DISABLED', 1, true) ~= nil)

            OnAutoHuntButtonClicked(200, 1)
            AutoHuntTipHandler(extermCtrl)
            local extermOn = (string.find(TooltipTexts.help, 'ENABLED', 1, true) ~= nil) and (DirtyCalls >= 1)

            OnAutoHuntButtonClicked(200, 2)
            AutoHuntTipHandler(warCtrl)
            local warOn = (string.find(TooltipTexts.title, 'Auto-Attack', 1, true) ~= nil)
                and (string.find(TooltipTexts.help, 'ENABLED', 1, true) ~= nil)

            return extermOff and extermOn and warOn
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenMapWithRevealedWaterPlots_WhenLandUnitEnablesExterminationWithoutEmbarkation_ThenItDoesNotCrashOnCanEmbarkAndAvoidsOtherLandmasses()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {}, {}, {}) -- no Planetary Survey yet
            MakeTeam(21, {})

            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city, area = 1 })
            MakePlot({ x = 1, y = 0, water = true, area = 2 }) -- revealed ocean plot!
            MakePlot({ x = 2, y = 0, area = 3, improvement = 10 }) -- empty nest on unreachable island!
            MakePlot({ x = 5, y = 0, area = 1 })
            MakePlot({ x = 6, y = 0, area = 1, revealed = {} }) -- fog frontier on SAME landmass

            local marine = MakeUnit({ id = 700, owner = 0, team = 0, x = 0, y = 0, domain = DomainTypes.DOMAIN_LAND })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = {} })

            LuaEvents.AutoHunt_ToggleMode(0, 700, 'HUNT_ALIENS')

            -- Must NOT log any error, must ignore unreachable island (2,0), must move to same-continent frontier (5,0)
            for _, line in ipairs(PrintLog) do
                if string.find(line, 'Error executing step', 1, true) ~= nil then
                    return false
                end
            end

            return (#marine.pushMissionCalls >= 1)
                and (marine.pushMissionCalls[1].mission == MissionTypes.MISSION_MOVE_TO)
                and (marine.pushMissionCalls[1].x == 5 and marine.pushMissionCalls[1].y == 0)
                and (marine.moves == 0 or marine.activity == ActivityTypes.ACTIVITY_SLEEP)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLandUnitWhoseMoveIsBlockedOrRangedAttackKeepsMoves_WhenExterminationRuns_ThenUnitEntersSleepSoEndTurnDoesNotPromptOrders()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})

            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 2, y = 0 })
            MakePlot({ x = 3, y = 0, revealed = {} })

            local blockedMarine = MakeUnit({ id = 701, owner = 0, team = 0, x = 0, y = 0, moveBlocked = true })
            local alien = MakeUnit({ id = 799, owner = 21, team = 21, x = 2, y = 0 })
            Plots['2,0'].units = { alien }
            local ranger = MakeUnit({ id = 702, owner = 0, team = 0, x = 0, y = 0, ranged = true, range = 2, rangedKeepsMoves = true })

            MakePlayer({ id = 0, team = 0, units = { blockedMarine, ranger }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.AutoHunt_ToggleMode(0, 701, 'HUNT_ALIENS')
            LuaEvents.AutoHunt_ToggleMode(0, 702, 'HUNT_ALIENS')

            -- Both still have moves > 0, so both MUST be put in MISSION_SLEEP so End Turn doesn't say 'unit needs orders'
            return (blockedMarine.activity == ActivityTypes.ACTIVITY_SLEEP)
                and (ranger.activity == ActivityTypes.ACTIVITY_SLEEP)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenUnitMovingToDistantTarget_WhenMoveLeavesQueuedMultiTurnMission_ThenAutoHuntPopsQueuedTailSoNextTurnDoesNotCancelMode()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 5, y = 0 })
            MakePlot({ x = 6, y = 0, revealed = {} })

            local marine = MakeUnit({ id = 703, owner = 0, team = 0, x = 0, y = 0, moveLeavesQueuedMission = true })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 703, 'HUNT_ALIENS')

            return (marine.popMissionCalls >= 1)
                and (marine.activity ~= ActivityTypes.ACTIVITY_MISSION)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLandUnitInExtermination_WhenNextTurnBeginsViaPlayerDoTurn_ThenUnitActsImmediatelyDuringPlayerDoTurnAndNeverWaitsForOrders()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 2, y = 0 })
            MakePlot({ x = 3, y = 0, revealed = {} })

            local marine = MakeUnit({ id = 801, owner = 0, team = 0, x = 0, y = 0, moves = 0 })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            -- Enable on Turn 1 with 0 moves left (unit stays ACTIVITY_AWAKE)
            LuaEvents.AutoHunt_ToggleMode(0, 801, 'HUNT_ALIENS')
            local countAfterTurn1 = #marine.pushMissionCalls

            -- Turn 2 starts: C++ refills moves and fires PlayerDoTurn(0) BEFORE UI checks for ready units
            marine.moves = 120
            marine.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)

            -- Unit must ALREADY have acted during PlayerDoTurn(0) so UI never highlights it as waiting for orders!
            local actedInPlayerDoTurn = (#marine.pushMissionCalls > countAfterTurn1)
                and (marine.moves == 0 or marine.activity == ActivityTypes.ACTIVITY_SLEEP)

            -- Firing ActivePlayerTurnStart and ActivePlayerTurnEnd must NOT double-run or wake it
            local callsAfterDoTurn = #marine.pushMissionCalls
            Events.ActivePlayerTurnStart.Fire()
            Events.ActivePlayerTurnEnd.Fire()

            return actedInPlayerDoTurn and (#marine.pushMissionCalls == callsAfterDoTurn)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLongRangeMoveBlocked_WhenExterminationRuns_ThenUnitFallsBackToBestPassableAdjacentStep()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 1, y = 0 })
            MakePlot({ x = 5, y = 0 })
            MakePlot({ x = 6, y = 0, revealed = {} })

            local marine = MakeUnit({ id = 802, owner = 0, team = 0, x = 0, y = 0, blockFarMovesOnly = true })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 802, 'HUNT_ALIENS')

            -- First tries (5,0) which fails to move, then falls back to adjacent (1,0) and succeeds!
            return (marine.x == 1 and marine.y == 0) and (marine.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenEmbarkationUnlockedAndOceanNestRevealed_WhenLandAndSeaUnitsRunExtermination_ThenLandIgnoresOceanNestWhileSeaClearsIt()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {}, {}, { [1] = true }) -- TECH_PLANETARY_SURVEY unlocked
            local city = MakeCity({ id = 1, x = 0, y = 0, coastal = true })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 1, y = 0, water = true, improvement = 11 }) -- IMPROVEMENT_ALIEN_NEST_OCEAN
            MakePlot({ x = 0, y = 2 })
            MakePlot({ x = 0, y = 3, revealed = {} }) -- land frontier

            local marine = MakeUnit({ id = 803, owner = 0, team = 0, x = 0, y = 0, domain = DomainTypes.DOMAIN_LAND })
            local gunboat = MakeUnit({ id = 804, owner = 0, team = 0, x = 0, y = 0, domain = DomainTypes.DOMAIN_SEA })
            MakePlayer({ id = 0, team = 0, units = { marine, gunboat }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 803, 'HUNT_ALIENS')
            LuaEvents.AutoHunt_ToggleMode(0, 804, 'HUNT_ALIENS')

            local landIgnoredOceanNest = (marine.x == 0 and marine.y == 2)
            local seaClearedOceanNest = (gunboat.x == 1 and gunboat.y == 0)
            return landIgnoredOceanNest and seaClearedOceanNest
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenArtilleryWhoseSleepMissionIsRejectedByEngine_WhenMoveLeaves60Moves_ThenAutoHuntFallsBackToSkipOrFinishMovesSoUnitNeverWaitsForOrders()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 1, y = 0 })
            MakePlot({ x = 5, y = 0 })
            MakePlot({ x = 6, y = 0, revealed = {} })

            -- Artillery (UNIT_SIEGE) rejects MISSION_SLEEP in CivBE because it can fortify!
            local artillery = MakeUnit({
                id = 901, owner = 0, team = 0, x = 0, y = 0,
                ranged = true, range = 2, moves = 120, maxMoves = 120,
                mustSetUp = true, isSetUp = false,
                rejectSleepMission = true, moveBlocked = true
            })
            MakePlayer({ id = 0, team = 0, units = { artillery }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 901, 'HUNT_ALIENS')

            -- Must NEVER stay ACTIVITY_AWAKE with moves > 0!
            return (artillery.moves == 0) or (artillery.activity ~= ActivityTypes.ACTIVITY_AWAKE)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenArtilleryWithMustSetUpInRangeOfAlien_WhenExterminationRunsWith120Moves_ThenItSetsUpAndFiresRangedInSameTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 5, y = 5 })
            local alien = MakeUnit({ id = 910, owner = 21, team = 21, x = 7, y = 5 })
            MakePlot({ x = 7, y = 5, units = { alien } })

            local artillery = MakeUnit({
                id = 902, owner = 0, team = 0, x = 5, y = 5,
                ranged = true, range = 2, moves = 120, maxMoves = 120,
                mustSetUp = true, isSetUp = false, rejectSleepMission = true
            })
            MakePlayer({ id = 0, team = 0, units = { artillery }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.AutoHunt_ToggleMode(0, 902, 'HUNT_ALIENS')

            -- Sets up (120 -> 60) and fires RangeStrike at (7,5) (60 -> 0) in the same turn!
            return (artillery.isSetUp == true)
                and (#artillery.rangeStrikeCalls == 1)
                and (artillery.rangeStrikeCalls[1].x == 7 and artillery.rangeStrikeCalls[1].y == 5)
                and (artillery.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenArtilleryWithMustSetUpOneTileOutsideRange_WhenExterminationRuns_ThenItMovesIntoRangeAndSetsUpWithRemainingMove()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 4, y = 5 })
            MakePlot({ x = 5, y = 5 })
            local alien = MakeUnit({ id = 911, owner = 21, team = 21, x = 7, y = 5 })
            MakePlot({ x = 7, y = 5, units = { alien } })

            local artillery = MakeUnit({
                id = 903, owner = 0, team = 0, x = 4, y = 5,
                ranged = true, range = 2, moves = 120, maxMoves = 120,
                mustSetUp = true, isSetUp = false, rejectSleepMission = true,
                blockFarMovesOnly = true, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { artillery }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.AutoHunt_ToggleMode(0, 903, 'HUNT_ALIENS')

            -- Moves 1 tile to (5,5) (120->60), then immediately sets up (60->0) ready to fire next turn!
            return (artillery.x == 5 and artillery.y == 5)
                and (artillery.isSetUp == true)
                and (artillery.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenFastUnitWith240MovesWhoseFarMoveIsBlocked_WhenExterminationRuns_ThenSubStepLoopUsesAllMovesAcrossMultipleAdjacentHops()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 1, y = 0 })
            MakePlot({ x = 2, y = 0 })
            MakePlot({ x = 3, y = 0 })
            MakePlot({ x = 4, y = 0 })
            MakePlot({ x = 5, y = 0 })
            MakePlot({ x = 6, y = 0, revealed = {} })

            local rover = MakeUnit({
                id = 904, owner = 0, team = 0, x = 0, y = 0,
                moves = 240, maxMoves = 240,
                blockFarMovesOnly = true, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { rover }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 904, 'HUNT_ALIENS')

            -- Should spend all 4 moves (0,0)->(4,0), not stop after 1 hop at (1,0)!
            return (rover.x == 4 and rover.y == 0) and (rover.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenRangedUnitOneTileOutsideRange_WhenExterminationRunsWith120Moves_ThenItMovesIntoRangeAndShootsOnSameTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            MakeTeam(21, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 4, y = 5 })
            MakePlot({ x = 5, y = 5 })
            local alien = MakeUnit({ id = 912, owner = 21, team = 21, x = 7, y = 5 })
            MakePlot({ x = 7, y = 5, units = { alien } })

            local ranger = MakeUnit({
                id = 905, owner = 0, team = 0, x = 4, y = 5,
                ranged = true, range = 2, moves = 120, maxMoves = 120,
                rejectSleepMission = true, blockFarMovesOnly = true, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { ranger }, cities = { city } })
            MakePlayer({ id = 21, team = 21, alien = true, units = { alien } })

            LuaEvents.AutoHunt_ToggleMode(0, 905, 'HUNT_ALIENS')

            return (ranger.x == 5 and ranger.y == 5)
                and (#ranger.rangeStrikeCalls == 1)
                and (ranger.rangeStrikeCalls[1].x == 7 and ranger.rangeStrikeCalls[1].y == 5)
                and (ranger.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenFortifiableUnitWhereBothSleepAndSkipAreRejected_WhenExterminationRuns_ThenFinishMovesClearsWaitingState()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0 })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })

            local marine = MakeUnit({
                id = 906, owner = 0, team = 0, x = 0, y = 0,
                moves = 120, rejectSleepMission = true, rejectSkipMission = true
            })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 906, 'HUNT_ALIENS')

            return (marine.finishMovesCalls == 1) and (marine.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenSubmarineEnteringOceanAlienNestInRisingTide_WhenMovesRemain_ThenItMovesOntoNestAndExecutesMissionPillageInSameTurn()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0, coastal = true })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 16, y = 10, water = true })
            local nestPlot = MakePlot({ x = 17, y = 11, water = true, improvement = 11 }) -- IMPROVEMENT_ALIEN_NEST_OCEAN

            local sub = MakeUnit({
                id = 245772, owner = 0, team = 0, x = 16, y = 10,
                domain = DomainTypes.DOMAIN_SEA, ranged = true, range = 2,
                moves = 120, maxMoves = 120, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { sub }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 245772, 'HUNT_ALIENS')

            -- Must enter (17,11) (120->60) AND immediately call MISSION_PILLAGE (60->0) destroying the nest!
            local pillaged = false
            for _, call in ipairs(sub.pushMissionCalls) do
                if call.mission == MissionTypes.MISSION_PILLAGE then pillaged = true end
            end

            return (sub.x == 17 and sub.y == 11)
                and pillaged
                and (not nestPlot:HasAlienNest())
                and (sub.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenSubmarineEndingTurnOnOceanAlienNestWithZeroMovesLeft_WhenNextTurnBegins_ThenItPillagesNestFirstAndThenContinuesMoving()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {})
            local city = MakeCity({ id = 1, x = 0, y = 0, coastal = true })
            MakePlot({ x = 0, y = 0, owner = 0, city = city })
            MakePlot({ x = 15, y = 11, water = true })
            MakePlot({ x = 16, y = 11, water = true })
            local nestPlot = MakePlot({ x = 17, y = 11, water = true, improvement = 11 }) -- ocean nest 2 tiles away
            MakePlot({ x = 18, y = 11, water = true })
            MakePlot({ x = 19, y = 11, water = true, revealed = {} }) -- fog frontier past the nest

            local sub = MakeUnit({
                id = 245773, owner = 0, team = 0, x = 15, y = 11,
                domain = DomainTypes.DOMAIN_SEA, ranged = true, range = 2,
                moves = 120, maxMoves = 120, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { sub }, cities = { city } })

            -- Turn 1: moves 2 tiles onto (17,11) spending all 120 moves -> nest still intact!
            LuaEvents.AutoHunt_ToggleMode(0, 245773, 'HUNT_ALIENS')
            local arrivedWithNestIntact = (sub.x == 17 and sub.y == 11) and nestPlot:HasAlienNest() and (sub.moves == 0)

            -- Turn 2: PlayerDoTurn -> sub MUST pillage (17,11) (120->60) AND then advance to (18,11) (60->0) without ping-ponging!
            sub.moves = 120
            sub.activity = ActivityTypes.ACTIVITY_AWAKE
            GameEvents.PlayerDoTurn.Fire(0)

            return arrivedWithNestIntact
                and (not nestPlot:HasAlienNest())
                and (sub.x == 18 and sub.y == 11)
                and (sub.moves == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenLandUnitWithEmbarkingTechAndCallableTableGameInfoTechnologies_WhenAlienNestAcrossWater_ThenLandUnitEmbarksAcrossWater()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            MakeTeam(0, {}, {}, { [1] = true }) -- TECH_PLANETARY_SURVEY (ID=1) unlocked
            local city = MakeCity({ id = 1, x = 0, y = 0, coastal = true })
            MakePlot({ x = 0, y = 0, owner = 0, area = 1, city = city })
            MakePlot({ x = 1, y = 0, area = 1 })
            MakePlot({ x = 2, y = 0, water = true, area = 2 })
            MakePlot({ x = 3, y = 0, area = 3, improvement = 10 })

            local marine = MakeUnit({
                id = 5001, owner = 0, team = 0, x = 1, y = 0,
                domain = DomainTypes.DOMAIN_LAND, ranged = false,
                moves = 120, maxMoves = 120, moveCostPerTile = 60
            })
            MakePlayer({ id = 0, team = 0, units = { marine }, cities = { city } })

            LuaEvents.AutoHunt_ToggleMode(0, 5001, 'HUNT_ALIENS')
            return (marine.x >= 2)
        ");
        Assert.True(ok.Boolean);
    }
}
