using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// In-process BDD tests verifying Save/Load persistence across fresh Lua runtimes
/// for AutoHunt, SentryOverwatch (Land/Air/Orbital), and AutoBuild.
/// </summary>
public sealed class TacticalStateStoreBddTests
{
    private static readonly string InGameDir = RepoPaths.ModFile("UI", "InGame");

    private static Script CreateFullRuntime(string initialScriptData, bool disablePlayerScriptData = false, Dictionary<string, string>? sharedSaveDb = null)
    {
        var script = new Script(CoreModules.Preset_SoftSandbox);
        sharedSaveDb ??= new Dictionary<string, string>();

        script.Globals["__InitialScriptData"] = initialScriptData ?? string.Empty;
        script.Globals["__DisablePlayerScriptData"] = disablePlayerScriptData;
        script.Globals["__SaveDbGet"] = (Func<string, string?>)(k => sharedSaveDb.TryGetValue(k, out var v) ? v : null);
        script.Globals["__SaveDbSet"] = (Action<string, string>)((k, v) => sharedSaveDb[k] = v);

        script.DoString(@"
            MissionTypes = {
                MISSION_MOVE_TO = 1, MISSION_SLEEP = 2, MISSION_HEAL = 3,
                MISSION_SKIP = 4, MISSION_SET_UP_FOR_RANGED_ATTACK = 5,
                MISSION_PILLAGE = 6, MISSION_ALERT = 10, MISSION_RANGE_ATTACK = 20
            }
            ActivityTypes = {
                ACTIVITY_AWAKE = 0, ACTIVITY_HOLD = 1, ACTIVITY_SLEEP = 2,
                ACTIVITY_HEAL = 3, ACTIVITY_SENTRY = 4, ACTIVITY_INTERCEPT = 5, ACTIVITY_MISSION = 6
            }
            DomainTypes = { DOMAIN_SEA = 0, DOMAIN_AIR = 1, DOMAIN_LAND = 2, DOMAIN_IMMOBILE = 3, DOMAIN_HOVER = 4 }
            OrderTypes = { ORDER_TRAIN = 0, ORDER_CONSTRUCT = 1, ORDER_CREATE = 2, ORDER_MAINTAIN = 3 }
            AdvisorTypes = { ADVISOR_ECONOMIC = 0, ADVISOR_MILITARY = 1, ADVISOR_SCIENCE = 2, ADVISOR_CULTURE = 3, ADVISOR_GROWTH = 4, NUM_ADVISOR_TYPES = 5 }
            GameDefines = { MAX_MAJOR_CIVS = 8, MOVE_DENOMINATOR = 60 }

            local function makeEvent()
                local listeners = {}
                return {
                    Add = function(fn) table.insert(listeners, fn) end,
                    Fire = function(...) for _, fn in ipairs(listeners) do fn(...) end end
                }
            end
            local function makeLuaEvent()
                local listeners = {}
                return setmetatable({
                    Add = function(fn) table.insert(listeners, fn) end
                }, {
                    __call = function(_, ...) for _, fn in ipairs(listeners) do fn(...) end end
                })
            end

            GameEvents = { UnitSetXY = makeEvent(), PlayerDoTurn = makeEvent() }
            Events = {
                ActivePlayerTurnStart = makeEvent(),
                ActivePlayerTurnEnd = makeEvent(),
                SerialEventCityInfoDirty = makeEvent(),
                SerialEventUnitInfoDirty = makeEvent(),
                LoadScreenClose = makeEvent(),
                AddPopupTextEvent = function() end
            }
            LuaEvents = {
                AutoHunt_ToggleMode = makeLuaEvent(),
                AutoHunt_QueryMode = makeLuaEvent(),
                SentryOverwatch_ToggleAirUnit = makeLuaEvent(),
                SentryOverwatch_QueryAirUnit = makeLuaEvent(),
                SentryOverwatch_AirStateChanged = makeLuaEvent(),
                SentryOverwatch_ToggleOrbitalUnit = makeLuaEvent(),
                SentryOverwatch_QueryOrbitalUnit = makeLuaEvent(),
                AutoBuild_ToggleCity = makeLuaEvent(),
                AutoBuild_QueryCity = makeLuaEvent()
            }

            Modding = {
                OpenSaveData = function()
                    return {
                        GetValue = function(k) return __SaveDbGet(k) end,
                        SetValue = function(k, v) __SaveDbSet(k, v) end
                    }
                end
            }

            BuildingClassesMap = {
                BUILDINGCLASS_CLINIC = { MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 },
                BUILDINGCLASS_RELIC = { MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 }
            }
            BuildingsList = {
                { ID = 1, Type = 'BUILDING_CLINIC', BuildingClass = 'BUILDINGCLASS_CLINIC', Cost = 80 },
                { ID = 2, Type = 'BUILDING_RELIC', BuildingClass = 'BUILDINGCLASS_RELIC', Cost = 60 }
            }
            local buildingsTable = {}
            for _, b in ipairs(BuildingsList) do buildingsTable[b.ID] = b end
            setmetatable(buildingsTable, {
                __call = function()
                    local i = 0
                    return function() i = i + 1; return BuildingsList[i] end
                end
            })
            local techsList = { { ID = 1, Type = 'TECH_PLANETARY_SURVEY', AllowsEmbarking = true } }
            local techsTable = {}
            for _, t in ipairs(techsList) do techsTable[t.ID] = t end
            setmetatable(techsTable, {
                __call = function()
                    local i = 0
                    return function() i = i + 1; return techsList[i] end
                end
            })
            GameInfo = {
                BuildingClasses = BuildingClassesMap,
                Buildings = buildingsTable,
                Technologies = techsTable,
                Improvements = {}
            }

            PrintLog = {}
            function print(msg) table.insert(PrintLog, tostring(msg)) end
            function Vector2(x, y) return { x = x, y = y } end
            function ToHexFromGrid(v) return v end
            function HexToWorld(v) return v end

            Teams = { [0] = { IsAtWar = function() return false end, IsHasTech = function() return true end } }
            Players = {}
            Plots = {}
            PlotList = {}
            Map = {
                GetNumPlots = function() return #PlotList end,
                GetPlotByIndex = function(i) return PlotList[i + 1] end,
                GetPlot = function(x, y) return Plots[x .. ',' .. y] end,
                GetPlotXY = function(bx, by, dx, dy) return Plots[(bx + dx) .. ',' .. (by + dy)] end,
                PlotDistance = function(x1, y1, x2, y2) return math.max(math.abs(x1 - x2), math.abs(y1 - y2)) end
            }

            Game = {
                GetActivePlayer = function() return 0 end,
                GetActiveTeam = function() return 0 end,
                SetAdvisorRecommenderCity = function() end,
                IsBuildingRecommended = function() return false end,
                CityPushOrder = function(city, orderType, data1)
                    city.queueLength = 1
                    city.productionBuilding = (orderType == OrderTypes.ORDER_CONSTRUCT) and data1 or -1
                    city.productionProcess = -1
                end
            }

            function MakeUnit(opts)
                return {
                    id = opts.id, owner = opts.owner or 0, x = opts.x or 1, y = opts.y or 1,
                    hp = opts.hp or 100, moves = opts.moves or 120, maxMoves = opts.maxMoves or 120,
                    domain = opts.domain or DomainTypes.DOMAIN_LAND,
                    activity = opts.activity or ActivityTypes.ACTIVITY_AWAKE,
                    ranged = opts.ranged or false, orbital = opts.orbital or false, inOrbit = opts.inOrbit or false,
                    combat = opts.combat ~= false, dead = opts.dead or false, transport = opts.transport,
                    GetID = function(self) return self.id end,
                    GetOwner = function(self) return self.owner end,
                    GetName = function(self) return 'U' .. tostring(self.id) end,
                    GetX = function(self) return self.x end,
                    GetY = function(self) return self.y end,
                    GetPlot = function(self) return Map.GetPlot(self.x, self.y) end,
                    GetCurrHitPoints = function(self) return self.hp end,
                    GetMaxHitPoints = function(self) return 100 end,
                    GetMoves = function(self) return self.moves end,
                    MaxMoves = function(self) return self.maxMoves end,
                    GetDomainType = function(self) return self.domain end,
                    GetActivityType = function(self) return self.activity end,
                    IsDead = function(self) return self.dead end,
                    IsDelayedDeath = function(self) return false end,
                    IsCombatUnit = function(self) return self.combat end,
                    IsRanged = function(self) return self.ranged end,
                    IsOrbitalUnit = function(self) return self.orbital end,
                    IsInOrbit = function(self) return self.inOrbit end,
                    IsEmbarked = function(self) return false end,
                    IsOutOfAttacks = function(self) return false end,
                    IsCargo = function(self) return self.transport ~= nil end,
                    GetTransportUnit = function(self) return self.transport end,
                    Range = function(self) return self.ranged and 2 or 0 end,
                    CanRangeStrikeAt = function(self) return false end,
                    PushMission = function(self, m)
                        if m == MissionTypes.MISSION_SLEEP then self.activity = ActivityTypes.ACTIVITY_SLEEP
                        elseif m == MissionTypes.MISSION_SKIP then self.moves = 0 end
                    end,
                    FinishMoves = function(self) self.moves = 0 end
                }
            end

            function MakeCity(opts)
                return {
                    id = opts.id, owner = opts.owner or 0, name = opts.name or ('City_' .. tostring(opts.id)),
                    queueLength = opts.queueLength or 0,
                    productionBuilding = opts.productionBuilding or -1,
                    productionUnit = opts.productionUnit or -1,
                    productionProject = opts.productionProject or -1,
                    productionProcess = opts.productionProcess or -1,
                    constructible = opts.constructible or {},
                    GetID = function(self) return self.id end,
                    GetOwner = function(self) return self.owner end,
                    GetName = function(self) return self.name end,
                    IsPuppet = function(self) return false end,
                    IsRazing = function(self) return false end,
                    IsResistance = function(self) return false end,
                    IsOutpost = function(self) return false end,
                    GetOrderQueueLength = function(self) return self.queueLength end,
                    GetProductionBuilding = function(self) return self.productionBuilding end,
                    GetProductionUnit = function(self) return self.productionUnit end,
                    GetProductionProject = function(self) return self.productionProject end,
                    GetProductionProcess = function(self) return self.productionProcess end,
                    CanConstruct = function(self, bID) return self.constructible[bID] == true end,
                    GetBuildingProductionNeeded = function(self, bID) return bID == 2 and 60 or 80 end
                }
            end

            function SetupWorld(units, cities)
                local unitMap, cityMap = {}, {}
                for _, u in ipairs(units) do unitMap[u.id] = u end
                for _, c in ipairs(cities) do cityMap[c.id] = c end
                local p = {
                    id = 0, alive = true, scriptData = __InitialScriptData,
                    units = units, cities = cities,
                    GetTeam = function() return 0 end,
                    IsAlive = function(self) return self.alive end,
                    IsAlien = function() return false end,
                    GetUnitByID = function(self, id) return unitMap[id] end,
                    GetCityByID = function(self, id) return cityMap[id] end,
                    Units = function(self) local i = 0; return function() i = i + 1; return self.units[i] end end,
                    Cities = function(self) local i = 0; return function() i = i + 1; return self.cities[i] end end
                }
                if not __DisablePlayerScriptData then
                    p.GetScriptData = function(self) return self.scriptData end
                    p.SetScriptData = function(self, s) self.scriptData = s end
                end
                Players[0] = p
                return p
            end
        ");

        var loaded = new HashSet<string>();
        script.Globals["include"] = (Action<string>)(name =>
        {
            if (!loaded.Add(name)) return;
            var path = Path.Combine(InGameDir, name + ".lua");
            Assert.True(File.Exists(path), $"Included Lua file not found: {path}");
            script.DoString(File.ReadAllText(path));
        });

        foreach (var mod in new[] { "TacticalStateStore", "SentryOverwatch", "AutoHunt", "AutoBuild" })
        {
            var path = Path.Combine(InGameDir, mod + ".lua");
            Assert.True(File.Exists(path), $"Module Lua file not found: {path}");
            script.DoString(File.ReadAllText(path));
        }

        return script;
    }

    [Fact]
    public void GivenModesEnabledAcrossAutoHuntOverwatchAndAutoBuild_WhenSavedAndReloadedIntoFreshRuntime_ThenAllSurvivingModesRestoreAndDeadEntriesPrune()
    {
        // Runtime 1: play, enable modes, save to Player ScriptData (with pre-existing foreign data)
        var rt1 = CreateFullRuntime("FOREIGN_SCENARIO_FLAG=42");
        var savedScriptData = rt1.DoString(@"
            local carrier = MakeUnit({ id = 900, x = 5, y = 5, domain = DomainTypes.DOMAIN_SEA })
            local hunterAliens = MakeUnit({ id = 10, x = 2, y = 2, domain = DomainTypes.DOMAIN_LAND })
            local hunterWar = MakeUnit({ id = 11, x = 3, y = 3, domain = DomainTypes.DOMAIN_LAND })
            local hunterDoomed = MakeUnit({ id = 12, x = 4, y = 4, domain = DomainTypes.DOMAIN_LAND })
            local sentryLand = MakeUnit({ id = 20, x = 6, y = 6, ranged = true, activity = ActivityTypes.ACTIVITY_SENTRY })
            local jet = MakeUnit({ id = 30, x = 5, y = 5, domain = DomainTypes.DOMAIN_AIR, transport = carrier })
            local sat = MakeUnit({ id = 40, x = 8, y = 8, ranged = true, orbital = true, inOrbit = true })
            local city1 = MakeCity({ id = 500, name = 'Central', constructible = { [1] = true, [2] = true } })
            local city2 = MakeCity({ id = 501, name = 'RazedLater', constructible = { [1] = true } })

            local player = SetupWorld({ carrier, hunterAliens, hunterWar, hunterDoomed, sentryLand, jet, sat }, { city1, city2 })

            -- Enable AutoHunt modes
            LuaEvents.AutoHunt_ToggleMode(0, 10, 'HUNT_ALIENS')
            LuaEvents.AutoHunt_ToggleMode(0, 11, 'HUNT_WAR')
            LuaEvents.AutoHunt_ToggleMode(0, 12, 'HUNT_ALIENS')

            -- Enable Land Sentry (captured via PlayerDoTurn), Air Overwatch, and Orbital Overwatch
            GameEvents.PlayerDoTurn.Fire(0)
            LuaEvents.SentryOverwatch_ToggleAirUnit(0, 30)
            LuaEvents.SentryOverwatch_ToggleOrbitalUnit(0, 40)

            -- Enable AutoBuild on both cities (city1 queues Relic ID=2)
            LuaEvents.AutoBuild_ToggleCity(0, 500)
            LuaEvents.AutoBuild_ToggleCity(0, 501)

            return player:GetScriptData()
        ").String;

        Assert.Contains("FOREIGN_SCENARIO_FLAG=42", savedScriptData);
        Assert.Contains("[TOW_V1]", savedScriptData);

        // Runtime 2: brand new Lua state simulating reloading the .CivBESave file
        // (hunterDoomed id=12 and city2 id=501 are gone; city1 is still building Relic ID=2)
        var rt2 = CreateFullRuntime(savedScriptData);
        var restoredOk = rt2.DoString(@"
            local carrier = MakeUnit({ id = 900, x = 5, y = 5, domain = DomainTypes.DOMAIN_SEA })
            local hunterAliens = MakeUnit({ id = 10, x = 2, y = 2, domain = DomainTypes.DOMAIN_LAND })
            local hunterWar = MakeUnit({ id = 11, x = 3, y = 3, domain = DomainTypes.DOMAIN_LAND })
            local sentryLand = MakeUnit({ id = 20, x = 6, y = 6, ranged = true, activity = ActivityTypes.ACTIVITY_AWAKE })
            local jet = MakeUnit({ id = 30, x = 5, y = 5, domain = DomainTypes.DOMAIN_AIR, transport = carrier })
            local sat = MakeUnit({ id = 40, x = 8, y = 8, ranged = true, orbital = true, inOrbit = true })
            local city1 = MakeCity({ id = 500, name = 'Central', queueLength = 1, productionBuilding = 2, constructible = { [1] = true, [2] = true } })

            local player = SetupWorld({ carrier, hunterAliens, hunterWar, sentryLand, jet, sat }, { city1 })
            Events.LoadScreenClose.Fire()

            local qAh10, qAh11, qAh12 = {}, {}, {}
            LuaEvents.AutoHunt_QueryMode(0, 10, qAh10)
            LuaEvents.AutoHunt_QueryMode(0, 11, qAh11)
            LuaEvents.AutoHunt_QueryMode(0, 12, qAh12)

            local qAir, qOrb = {}, {}
            LuaEvents.SentryOverwatch_QueryAirUnit(0, 30, qAir)
            LuaEvents.SentryOverwatch_QueryOrbitalUnit(0, 40, qOrb)

            local qAb1, qAb2 = {}, {}
            LuaEvents.AutoBuild_QueryCity(0, 500, qAb1)
            LuaEvents.AutoBuild_QueryCity(0, 501, qAb2)

            -- Verify foreign data is still preserved after reload & prune
            local foreignIntact = string.find(player:GetScriptData(), 'FOREIGN_SCENARIO_FLAG=42', 1, true) ~= nil

            return (qAh10.mode == 'HUNT_ALIENS')
                and (qAh11.mode == 'HUNT_WAR')
                and (qAh12.mode == 'NONE')
                and (qAir.enabled == true)
                and (qOrb.enabled == true)
                and (qAb1.enabled == true)
                and (qAb2.enabled == false)
                and foreignIntact
        ");
        Assert.True(restoredOk.Boolean);
    }

    [Fact]
    public void GivenPlayerScriptDataUnavailable_WhenModesSavedAndReloaded_ThenModdingOpenSaveDataFallbackPersistsModes()
    {
        var sharedDb = new Dictionary<string, string>();

        var rt1 = CreateFullRuntime(string.Empty, disablePlayerScriptData: true, sharedSaveDb: sharedDb);
        rt1.DoString(@"
            local hunter = MakeUnit({ id = 15, x = 2, y = 2 })
            local city = MakeCity({ id = 600, constructible = { [2] = true } })
            SetupWorld({ hunter }, { city })
            LuaEvents.AutoHunt_ToggleMode(0, 15, 'HUNT_ALIENS')
            LuaEvents.AutoBuild_ToggleCity(0, 600)
        ");

        Assert.NotEmpty(sharedDb);

        var rt2 = CreateFullRuntime(string.Empty, disablePlayerScriptData: true, sharedSaveDb: sharedDb);
        var ok = rt2.DoString(@"
            local hunter = MakeUnit({ id = 15, x = 2, y = 2 })
            local city = MakeCity({ id = 600, queueLength = 1, productionBuilding = 2, constructible = { [2] = true } })
            SetupWorld({ hunter }, { city })
            Events.LoadScreenClose.Fire()

            local qAh, qAb = {}, {}
            LuaEvents.AutoHunt_QueryMode(0, 15, qAh)
            LuaEvents.AutoBuild_QueryCity(0, 600, qAb)
            return (qAh.mode == 'HUNT_ALIENS') and (qAb.enabled == true)
        ");
        Assert.True(ok.Boolean);
    }
}
