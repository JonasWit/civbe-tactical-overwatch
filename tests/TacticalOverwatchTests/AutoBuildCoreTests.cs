using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// Unit tests for the pure functional Lua core (AutoBuildCore.lua).
/// </summary>
public sealed class AutoBuildCoreTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoBuildCore.lua");

    private static Script LoadCore()
    {
        Assert.True(File.Exists(CoreLuaPath), $"AutoBuildCore Lua file not found: {CoreLuaPath}");
        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.DoString(File.ReadAllText(CoreLuaPath));
        return script;
    }

    [Fact]
    public void IsNormalBuildingClassExcludesWorldWondersNationalWondersAndTeamWonders()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local normal = AutoBuildCore.IsNormalBuildingClass({ MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = -1 })
            local worldWonder = AutoBuildCore.IsNormalBuildingClass({ MaxGlobalInstances = 1, MaxPlayerInstances = -1, MaxTeamInstances = -1 })
            local nationalWonder = AutoBuildCore.IsNormalBuildingClass({ MaxGlobalInstances = -1, MaxPlayerInstances = 1, MaxTeamInstances = -1 })
            local teamWonder = AutoBuildCore.IsNormalBuildingClass({ MaxGlobalInstances = -1, MaxPlayerInstances = -1, MaxTeamInstances = 1 })
            local nilClass = AutoBuildCore.IsNormalBuildingClass(nil)

            return normal and (not worldWonder) and (not nationalWonder) and (not teamWonder) and (not nilClass)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void SelectNextBuildingPrioritizesMostAdvisorsThenCheapestCostThenLowestId()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local chosen = AutoBuildCore.SelectNextBuilding({
                { buildingID = 1, cost = 40,  advisorCount = 0, canConstruct = true, isNormalBuilding = true },
                { buildingID = 2, cost = 120, advisorCount = 1, canConstruct = true, isNormalBuilding = true },
                { buildingID = 3, cost = 200, advisorCount = 2, canConstruct = true, isNormalBuilding = true },
                { buildingID = 4, cost = 150, advisorCount = 2, canConstruct = true, isNormalBuilding = true },
                { buildingID = 5, cost = 30,  advisorCount = 3, canConstruct = true, isNormalBuilding = false }, -- Wonder: must be ignored
                { buildingID = 6, cost = 20,  advisorCount = 3, canConstruct = false, isNormalBuilding = true }  -- Cannot construct: must be ignored
            })
            -- Building 4 has 2 advisors (tied with 3) and lower cost (150 < 200); ignores wonder 5 and unbuildable 6
            return chosen ~= nil and chosen.buildingID == 4
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void SelectNextBuildingFallsBackToCheapestNormalBuildingWhenNoAdvisorRecommendsAny()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local chosen = AutoBuildCore.SelectNextBuilding({
                { buildingID = 10, cost = 180, advisorCount = 0, canConstruct = true, isNormalBuilding = true },
                { buildingID = 11, cost = 80,  advisorCount = 0, canConstruct = true, isNormalBuilding = true },
                { buildingID = 12, cost = 80,  advisorCount = 0, canConstruct = true, isNormalBuilding = true },
                { buildingID = 13, cost = 50,  advisorCount = 0, canConstruct = true, isNormalBuilding = false } -- Wonder ignored
            })
            -- Tied at cost 80 -> lowest buildingID 11 wins
            return chosen ~= nil and chosen.buildingID == 11
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void SelectNextBuildingReturnsNilWhenNoNormalBuildingIsConstructible()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local none1 = AutoBuildCore.SelectNextBuilding({})
            local none2 = AutoBuildCore.SelectNextBuilding({
                { buildingID = 1, cost = 100, advisorCount = 2, canConstruct = false, isNormalBuilding = true },
                { buildingID = 2, cost = 100, advisorCount = 2, canConstruct = true,  isNormalBuilding = false }
            })
            return (none1 == nil) and (none2 == nil)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void CityRegistryTracksMultipleCitiesIndependentlyAndPrunesMissingCities()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local reg = AutoBuildCore.CreateCityRegistry()
            local t1 = reg.Toggle(0, 100)
            local t2 = reg.Toggle(0, 200)
            local state1 = t1 and t2 and reg.IsEnabled(0, 100) and reg.IsEnabled(0, 200) and (not reg.IsEnabled(0, 300))

            local tOff = reg.Toggle(0, 100)
            local state2 = (not tOff) and (not reg.IsEnabled(0, 100)) and reg.IsEnabled(0, 200)

            reg.SetEnabled(0, 300, true)
            reg.PruneMissingCities(0, { [200] = true })
            local state3 = reg.IsEnabled(0, 200) and (not reg.IsEnabled(0, 300))

            return state1 and state2 and state3
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void HasManualProductionOverrideDetectsManualChangeButAllowsIdleAndExpectedBuilding()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local expected = { kind = 'BUILDING', id = 3 }
            local same = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'BUILDING', id = 3 })
            local finished = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'IDLE', id = -1 })
            local manualOtherBldg = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'BUILDING', id = 1 })
            local manualUnit = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'UNIT', id = 5 })
            local manualProcess = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'PROCESS', id = 0 })

            local expectedIdle = { kind = 'IDLE', id = -1 }
            local manualFromIdle = AutoBuildCore.HasManualProductionOverride(expectedIdle, { kind = 'UNIT', id = 2 })
            local stillIdle = AutoBuildCore.HasManualProductionOverride(expectedIdle, { kind = 'IDLE', id = -1 })

            return (not same) and (not finished) and manualOtherBldg and manualUnit and manualProcess
                and manualFromIdle and (not stillIdle)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void CanAutoReplaceOrderAllowsIdleAndProcessButProtectsInProgressBuildingsUnitsAndProjects()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local idle = AutoBuildCore.CanAutoReplaceOrder({ kind = 'IDLE', id = -1 })
            local proc = AutoBuildCore.CanAutoReplaceOrder({ kind = 'PROCESS', id = 0 })
            local nilOrder = AutoBuildCore.CanAutoReplaceOrder(nil)
            local bldg = AutoBuildCore.CanAutoReplaceOrder({ kind = 'BUILDING', id = 2 })
            local unit = AutoBuildCore.CanAutoReplaceOrder({ kind = 'UNIT', id = 5 })
            local proj = AutoBuildCore.CanAutoReplaceOrder({ kind = 'PROJECT', id = 1 })

            return idle and proc and nilOrder and (not bldg) and (not unit) and (not proj)
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void HasManualProductionOverrideIgnoresStaleReplacingOrderDuringAsyncCityPushOrderButCatchesThirdOrder()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local expected = { kind = 'BUILDING', id = 2 }
            local replacing = { kind = 'PROCESS', id = 0 }

            local staleProcess = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'PROCESS', id = 0 }, replacing)
            local thirdOrder = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'UNIT', id = 7 }, replacing)
            local differentProcess = AutoBuildCore.HasManualProductionOverride(expected, { kind = 'PROCESS', id = 1 }, replacing)

            return (not staleProcess) and thirdOrder and differentProcess
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void CityRegistryExportsAndImportsEntriesForPersistence()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local reg1 = AutoBuildCore.CreateCityRegistry()
            reg1.SetEnabled(0, 100, true, { kind = 'BUILDING', id = 9 })
            reg1.SetEnabled(0, 200, true, { kind = 'PROCESS', id = 0 })
            local exported = reg1.ExportEntries(0)

            local reg2 = AutoBuildCore.CreateCityRegistry()
            reg2.ImportEntries(0, exported)

            local e1 = reg2.GetExpectedOrder(0, 100)
            local e2 = reg2.GetExpectedOrder(0, 200)
            return reg2.IsEnabled(0, 100) and e1.kind == 'BUILDING' and e1.id == 9
                and reg2.IsEnabled(0, 200) and e2.kind == 'PROCESS' and e2.id == 0
        ");
        Assert.True(ok.Boolean);
    }
}
