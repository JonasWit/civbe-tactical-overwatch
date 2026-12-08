using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// In-process BDD tests exercising AutoBuild.lua across the fake CivBE runtime boundary.
/// </summary>
public sealed class AutoBuildBddTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoBuildCore.lua");

    private static readonly string AdapterLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoBuild.lua");

    private const string FakeCivBeHarnessLua = @"
        OrderTypes = {
            ORDER_TRAIN = 0,
            ORDER_CONSTRUCT = 1,
            ORDER_CREATE = 2,
            ORDER_MAINTAIN = 3
        }
        AdvisorTypes = {
            ADVISOR_ECONOMIC = 0,
            ADVISOR_MILITARY = 1,
            ADVISOR_SCIENCE = 2,
            ADVISOR_CULTURE = 3,
            ADVISOR_GROWTH = 4,
            NUM_ADVISOR_TYPES = 5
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

        GameEvents = { PlayerDoTurn = makeEvent() }
        Events = {
            ActivePlayerTurnStart = makeEvent(),
            SerialEventCityInfoDirty = makeEvent()
        }
        LuaEvents = {
            AutoBuild_ToggleCity = makeLuaEvent(),
            AutoBuild_QueryCity = makeLuaEvent()
        }

        PrintLog = {}
        function print(msg) table.insert(PrintLog, tostring(msg)) end

        BuildingClassesMap = {
            BUILDINGCLASS_CLINIC = { MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 },
            BUILDINGCLASS_RELIC = { MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 },
            BUILDINGCLASS_VIVARIUM = { MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 },
            BUILDINGCLASS_GENE_VAULT = { MaxGlobalInstances = 1, MaxPlayerInstances = -1, MaxTeamInstances = -1 },
            BUILDINGCLASS_HEADQUARTERS = { MaxGlobalInstances = -1, MaxPlayerInstances = 1, MaxTeamInstances = -1 }
        }
        BuildingsList = {
            { ID = 1, Type = 'BUILDING_CLINIC', BuildingClass = 'BUILDINGCLASS_CLINIC', Cost = 80 },
            { ID = 2, Type = 'BUILDING_RELIC', BuildingClass = 'BUILDINGCLASS_RELIC', Cost = 60 },
            { ID = 3, Type = 'BUILDING_VIVARIUM', BuildingClass = 'BUILDINGCLASS_VIVARIUM', Cost = 100 },
            { ID = 4, Type = 'BUILDING_GENE_VAULT', BuildingClass = 'BUILDINGCLASS_GENE_VAULT', Cost = 40 },
            { ID = 5, Type = 'BUILDING_HEADQUARTERS', BuildingClass = 'BUILDINGCLASS_HEADQUARTERS', Cost = 50 }
        }

        local buildingsTable = {}
        for _, b in ipairs(BuildingsList) do buildingsTable[b.ID] = b end
        setmetatable(buildingsTable, {
            __metatable = 'protected',
            __call = function()
                local i = 0
                return function() i = i + 1; return BuildingsList[i] end
            end
        })

        GameInfo = {
            BuildingClasses = BuildingClassesMap,
            Buildings = buildingsTable
        }

        RecommenderCity = nil
        PushOrderLog = {}
        DelayCityPushOrder = false
        Players = {}

        Game = {
            GetActivePlayer = function() return 0 end,
            SetAdvisorRecommenderCity = function(city) RecommenderCity = city end,
            IsBuildingRecommended = function(buildingID, advisorID)
                if RecommenderCity == nil or RecommenderCity.recommendations == nil then
                    return false
                end
                local advMap = RecommenderCity.recommendations[buildingID]
                return advMap ~= nil and advMap[advisorID] == true
            end,
            CityPushOrder = function(city, orderType, data1, bAlt, bShift, bCtrl)
                table.insert(PushOrderLog, {
                    cityID = city:GetID(), orderType = orderType, data1 = data1,
                    bAlt = bAlt, bShift = bShift, bCtrl = bCtrl
                })
                if not DelayCityPushOrder then
                    city.queueLength = 1
                    city.productionBuilding = (orderType == OrderTypes.ORDER_CONSTRUCT) and data1 or -1
                    city.productionUnit = -1
                    city.productionProject = -1
                    city.productionProcess = -1
                end
            end
        }

        function MakeCity(opts)
            return {
                id = opts.id,
                owner = opts.owner or 0,
                name = opts.name or ('City_' .. tostring(opts.id)),
                puppet = opts.puppet or false,
                razing = opts.razing or false,
                resistance = opts.resistance or false,
                outpost = opts.outpost or false,
                queueLength = opts.queueLength or 0,
                productionBuilding = opts.productionBuilding or -1,
                productionUnit = opts.productionUnit or -1,
                productionProject = opts.productionProject or -1,
                productionProcess = opts.productionProcess or -1,
                constructible = opts.constructible or {},
                costOverrides = opts.costOverrides or {},
                recommendations = opts.recommendations or {},
                GetID = function(self) return self.id end,
                GetOwner = function(self) return self.owner end,
                GetName = function(self) return self.name end,
                IsPuppet = function(self) return self.puppet end,
                IsRazing = function(self) return self.razing end,
                IsResistance = function(self) return self.resistance end,
                IsOutpost = function(self) return self.outpost end,
                GetOrderQueueLength = function(self) return self.queueLength end,
                GetProductionBuilding = function(self) return self.productionBuilding end,
                GetProductionUnit = function(self) return self.productionUnit end,
                GetProductionProject = function(self) return self.productionProject end,
                GetProductionProcess = function(self) return self.productionProcess end,
                CanConstruct = function(self, buildingID) return self.constructible[buildingID] == true end,
                GetBuildingProductionNeeded = function(self, buildingID)
                    if self.costOverrides[buildingID] ~= nil then return self.costOverrides[buildingID] end
                    for _, b in ipairs(BuildingsList) do
                        if b.ID == buildingID then return b.Cost end
                    end
                    return 999
                end
            }
        end

        function MakePlayer(opts)
            local cities = opts.cities or {}
            local cityMap = {}
            for _, c in ipairs(cities) do cityMap[c.id] = c end
            local p = {
                id = opts.id,
                alive = opts.alive ~= false,
                cities = cities,
                IsAlive = function(self) return self.alive end,
                GetCityByID = function(self, id) return cityMap[id] end,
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
            if (name == "AutoBuildCore")
            {
                script.DoString(File.ReadAllText(CoreLuaPath));
            }
        });
        script.DoString(File.ReadAllText(AdapterLuaPath));
        return script;
    }

    [Fact]
    public void GivenIdleCityWithAdvisorRecommendations_WhenAutoBuildToggledOn_ThenItSetsRecommenderCityAndQueuesAdvisorRecommendedNormalBuilding()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 10, owner = 0, name = 'Central',
                constructible = { [1] = true, [2] = true, [3] = true, [4] = true }, -- includes cheaper Relic(60) & Wonder(40)
                recommendations = {
                    [3] = { [AdvisorTypes.ADVISOR_ECONOMIC] = true, [AdvisorTypes.ADVISOR_GROWTH] = true }, -- Vivarium(100) recommended by 2 advisors
                    [4] = { [AdvisorTypes.ADVISOR_MILITARY] = true, [AdvisorTypes.ADVISOR_SCIENCE] = true, [AdvisorTypes.ADVISOR_CULTURE] = true } -- Wonder ignored
                }
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 10)

            local q = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 10, q)

            return q.enabled
                and (RecommenderCity == city)
                and (#PushOrderLog == 1)
                and (PushOrderLog[1].orderType == OrderTypes.ORDER_CONSTRUCT)
                and (PushOrderLog[1].data1 == 3)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenCityWithAutoBuildEnabled_WhenPlayerManuallySelectsUnitOrOtherBuilding_ThenAutoBuildCancelsImmediately()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 20, owner = 0, name = 'OutpostAlpha',
                constructible = { [1] = true, [2] = true, [4] = true }, -- Clinic(80), Relic(60), GeneVault Wonder(40)
                recommendations = {} -- no advisor recommendations -> picks cheapest normal building Relic (ID 2)
            })
            MakePlayer({ id = 0, cities = { city } })

            -- Enable Auto-Build -> immediately queues cheapest normal building Relic (ID 2)
            LuaEvents.AutoBuild_ToggleCity(0, 20)
            local queuedRelic = (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 2)

            -- Player manually switches production to a Unit -> SerialEventCityInfoDirty fires -> Auto-Build MUST cancel!
            city.queueLength = 1
            city.productionBuilding = -1
            city.productionUnit = 5
            Events.SerialEventCityInfoDirty.Fire()

            local qAfterManual = { enabled = true }
            LuaEvents.AutoBuild_QueryCity(0, 20, qAfterManual)

            -- When unit finishes next turn, Auto-Build must stay OFF and NOT queue anything!
            city.queueLength = 0
            city.productionUnit = -1
            GameEvents.PlayerDoTurn.Fire(0)

            return queuedRelic and (not qAfterManual.enabled) and (#PushOrderLog == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenCityCompletesAutoBuiltBuilding_WhenNextTurnBegins_ThenAutoBuildQueuesNextCheapestNormalBuildingAutomatically()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 25, owner = 0, name = 'BuilderCity',
                constructible = { [1] = true, [2] = true, [4] = true }, -- Clinic(80), Relic(60), Wonder(40)
                recommendations = {}
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 25)
            local builtFirst = (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 2)

            -- Turn 2: Relic finished! City is idle and Relic is no longer constructible -> queues Clinic (ID 1), ignores Wonder (ID 4)!
            city.constructible[2] = false
            city.queueLength = 0
            city.productionBuilding = -1
            GameEvents.PlayerDoTurn.Fire(0)

            return builtFirst and (#PushOrderLog == 2) and (PushOrderLog[2].data1 == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenAllNormalBuildingsAlreadyConstructed_WhenPlayerDoTurnFires_ThenCityStaysIdleCleanlyAndResumesWhenNewBuildingUnlocks()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 30, owner = 0, name = 'MaxedCity',
                constructible = { [4] = true, [5] = true }, -- only Wonders left
                recommendations = {}
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 30)
            GameEvents.PlayerDoTurn.Fire(0)
            local stayedIdle = (#PushOrderLog == 0)

            local q = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 30, q)
            local stayedEnabled = (q.enabled == true)

            -- Later tech unlocks Clinic (ID 1) -> resumes automatically on next turn!
            city.constructible[1] = true
            GameEvents.PlayerDoTurn.Fire(0)

            return stayedIdle and stayedEnabled and (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenPuppetOrRazingCity_WhenToggleAttempted_ThenAutoBuildRejectsAndDoesNotQueueOrders()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local puppet = MakeCity({ id = 40, owner = 0, puppet = true, constructible = { [2] = true } })
            local razing = MakeCity({ id = 41, owner = 0, razing = true, constructible = { [2] = true } })
            MakePlayer({ id = 0, cities = { puppet, razing } })

            LuaEvents.AutoBuild_ToggleCity(0, 40)
            LuaEvents.AutoBuild_ToggleCity(0, 41)

            local q1, q2 = { enabled = true }, { enabled = true }
            LuaEvents.AutoBuild_QueryCity(0, 40, q1)
            LuaEvents.AutoBuild_QueryCity(0, 41, q2)

            return (not q1.enabled) and (not q2.enabled) and (#PushOrderLog == 0)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenDeployedCityViewXmlAndLua_WhenAuditedAndClicked_ThenAutoBuildButtonRendersTogglesAndUpdatesGreenState()
    {
        var xmlPath = RepoPaths.ModFile("UI", "InGame", "CityView", "CityView.xml");
        var luaPath = RepoPaths.ModFile("UI", "InGame", "CityView", "CityView.lua");

        var xmlText = File.ReadAllText(xmlPath);
        Assert.Contains("ID=\"AutoBuildButton\"", xmlText);
        Assert.Contains("ID=\"AutoBuildButtonLabel\"", xmlText);

        var luaText = File.ReadAllText(luaPath);
        const string marker = "-- Auto-Build Buildings Toggle (AutoBuild.lua)";
        var startIdx = luaText.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(startIdx >= 0, "AutoBuild UI block not found in CityView.lua");
        var endIdx = luaText.IndexOf("if Controls.AutoBuildButton ~= nil then", startIdx, StringComparison.Ordinal);
        Assert.True(endIdx > startIdx);
        var snippet = luaText.Substring(startIdx, endIdx - startIdx);

        var script = CreateHarness();
        script.DoString(@"
            UiState = { hidden = false, color = 0, label = '', tooltip = '', refreshes = 0 }
            SelectedCity = nil
            UI = { GetHeadSelectedCity = function() return SelectedCity end }
            Locale = {
                ConvertTextKey = function(key)
                    local dict = {
                        TXT_KEY_TOW_AUTOBUILD_LABEL_ON = 'Auto-Build Buildings: ON',
                        TXT_KEY_TOW_AUTOBUILD_LABEL_OFF = 'Auto-Build Buildings: OFF',
                        TXT_KEY_TOW_AUTOBUILD_TT_ON = 'ENABLED',
                        TXT_KEY_TOW_AUTOBUILD_TT_OFF = 'DISABLED'
                    }
                    return dict[key] or key
                end
            }
            function OnCityViewUpdate() UiState.refreshes = UiState.refreshes + 1 end
            Controls = {
                AutoBuildButton = {
                    SetHide = function(self, h) UiState.hidden = h end,
                    SetColor = function(self, c) UiState.color = c end,
                    SetToolTipString = function(self, s) UiState.tooltip = s end,
                    RegisterCallback = function() end
                },
                AutoBuildButtonLabel = {
                    SetText = function(self, s) UiState.label = s end
                }
            }
        ");
        script.DoString(snippet);

        var ok = script.DoString(@"
            local city = MakeCity({ id = 77, owner = 0, name = 'TestCity', constructible = { [2] = true } })
            MakePlayer({ id = 0, cities = { city } })
            SelectedCity = city

            UpdateAutoBuildButton()
            local initiallyOff = (not UiState.hidden) and (UiState.color == 0xFFFFFFFF)
                and (string.find(UiState.label, 'OFF', 1, true) ~= nil)

            OnAutoBuildClick()
            local nowOn = (UiState.color == 0xFF20FF20)
                and (string.find(UiState.label, 'ON', 1, true) ~= nil)
                and (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 2)

            return initiallyOff and nowOn
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenCityRunningEnergyProcess_WhenAutoBuildToggledOnWithAsyncPushOrder_ThenItReplacesProcessAndDoesNotSelfCancel()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            DelayCityPushOrder = true
            local city = MakeCity({
                id = 80, owner = 0, name = 'EnergyCity',
                queueLength = 1, productionProcess = 0, -- PROCESS_ENERGY
                constructible = { [1] = true, [2] = true }
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 80)

            local qImmediate = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 80, qImmediate)

            city.productionProcess = -1
            city.productionBuilding = 2
            Events.SerialEventCityInfoDirty.Fire()

            local qSettled = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 80, qSettled)

            city.productionBuilding = -1
            city.productionProcess = 0
            Events.SerialEventCityInfoDirty.Fire()

            local qAfterManualProcess = { enabled = true }
            LuaEvents.AutoBuild_QueryCity(0, 80, qAfterManualProcess)

            return (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 2)
                and qImmediate.enabled and qSettled.enabled and (not qAfterManualProcess.enabled)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenCityRunningProcessWithNoBuildingsAvailable_WhenNewBuildingUnlocksLater_ThenAutoBuildReplacesProcessAutomatically()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 85, owner = 0, name = 'ScienceCity',
                queueLength = 1, productionProcess = 1, -- PROCESS_RESEARCH
                constructible = {}
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 85)
            local stayedOnProcess = (#PushOrderLog == 0) and (city.productionProcess == 1)

            local qBefore = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 85, qBefore)

            city.constructible[1] = true
            GameEvents.PlayerDoTurn.Fire(0)

            return stayedOnProcess and qBefore.enabled and (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 1)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void GivenCityMidBuildingUnit_WhenAutoBuildToggledOn_ThenItLetsUnitFinishFirstAndQueuesBuildingWhenIdle()
    {
        var script = CreateHarness();
        var ok = script.DoString(@"
            local city = MakeCity({
                id = 90, owner = 0, name = 'BarracksCity',
                queueLength = 1, productionUnit = 7,
                constructible = { [1] = true, [2] = true }
            })
            MakePlayer({ id = 0, cities = { city } })

            LuaEvents.AutoBuild_ToggleCity(0, 90)
            local unitPreserved = (#PushOrderLog == 0) and (city.productionUnit == 7)

            local qMid = { enabled = false }
            LuaEvents.AutoBuild_QueryCity(0, 90, qMid)

            city.queueLength = 0
            city.productionUnit = -1
            GameEvents.PlayerDoTurn.Fire(0)

            return unitPreserved and qMid.enabled and (#PushOrderLog == 1) and (PushOrderLog[1].data1 == 2)
        ");
        Assert.True(ok.Boolean);
    }
}
