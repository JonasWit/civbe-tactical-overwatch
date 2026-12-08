using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// Unit tests for the pure functional Lua core (AutoHuntCore.lua).
/// </summary>
public sealed class AutoHuntCoreTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "AutoHuntCore.lua");

    private static Script LoadCore()
    {
        Assert.True(File.Exists(CoreLuaPath), $"AutoHuntCore Lua file not found: {CoreLuaPath}");
        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.DoString(File.ReadAllText(CoreLuaPath));
        return script;
    }

    [Fact]
    public void TargetMatchingStrictlySeparatesAliensFromWarCivilizationsAndExcludesNeutrals()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local alienInExterm = AutoHuntCore.IsTargetMatchingMode('HUNT_ALIENS', { ownerID = 0, targetOwnerID = 21, isAtWar = false, targetIsAlien = true })
            local warInExterm   = AutoHuntCore.IsTargetMatchingMode('HUNT_ALIENS', { ownerID = 0, targetOwnerID = 1,  isAtWar = true,  targetIsAlien = false })
            local neutInExterm  = AutoHuntCore.IsTargetMatchingMode('HUNT_ALIENS', { ownerID = 0, targetOwnerID = 2,  isAtWar = false, targetIsAlien = false })

            local warInWar      = AutoHuntCore.IsTargetMatchingMode('HUNT_WAR', { ownerID = 0, targetOwnerID = 1,  isAtWar = true,  targetIsAlien = false })
            local alienInWar    = AutoHuntCore.IsTargetMatchingMode('HUNT_WAR', { ownerID = 0, targetOwnerID = 21, isAtWar = true,  targetIsAlien = true })
            local neutInWar     = AutoHuntCore.IsTargetMatchingMode('HUNT_WAR', { ownerID = 0, targetOwnerID = 2,  isAtWar = false, targetIsAlien = false })
            local selfInWar     = AutoHuntCore.IsTargetMatchingMode('HUNT_WAR', { ownerID = 0, targetOwnerID = 0,  isAtWar = true,  targetIsAlien = false })

            return alienInExterm and (not warInExterm) and (not neutInExterm)
                and warInWar and (not alienInWar) and (not neutInWar) and (not selfInWar)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void EvaluateAttackForMeleeRequiresSurvivalMarginAndWinningExchangeOrKill()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local winningTrade = AutoHuntCore.EvaluateAttack({
                isRanged = false, myHP = 100, targetHP = 100,
                expectedDamageDealt = 40, expectedDamageTaken = 20,
                minSurviveHP = 15, varianceMultiplier = 1.25
            })
            local losingTrade = AutoHuntCore.EvaluateAttack({
                isRanged = false, myHP = 100, targetHP = 100,
                expectedDamageDealt = 20, expectedDamageTaken = 35,
                minSurviveHP = 15, varianceMultiplier = 1.25
            })
            local riskyKill = AutoHuntCore.EvaluateAttack({
                isRanged = false, myHP = 35, targetHP = 25,
                expectedDamageDealt = 30, expectedDamageTaken = 20, -- 20*1.25 = 25 -> 35-25 = 10 < 15
                minSurviveHP = 15, varianceMultiplier = 1.25
            })
            local safeKillEvenIfHigherTaken = AutoHuntCore.EvaluateAttack({
                isRanged = false, myHP = 90, targetHP = 20,
                expectedDamageDealt = 25, expectedDamageTaken = 30, -- kills target AND 90-38 = 52 >= 15
                minSurviveHP = 15, varianceMultiplier = 1.25
            })
            local rangedShot = AutoHuntCore.EvaluateAttack({
                isRanged = true, myHP = 70, targetHP = 100,
                expectedDamageDealt = 28, expectedDamageTaken = 0
            })
            return winningTrade.canWin
                and (not losingTrade.canWin)
                and (not riskyKill.canWin)
                and safeKillEvenIfHigherTaken.canWin and safeKillEvenIfHigherTaken.isKill
                and rangedShot.canWin
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void SelectNearestFriendlyCityPicksClosestCityAndPrefersCoastalOrAquaticForNavalUnits()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local cities = {
                { cityID = 1, x = 1,  y = 1,  distance = 20, isReachableBySea = true },  -- capital far away
                { cityID = 2, x = 10, y = 10, distance = 4,  isReachableBySea = false }, -- inland city nearest
                { cityID = 3, x = 12, y = 12, distance = 6,  isReachableBySea = true }   -- coastal city nearest for sea
            }
            local landBest = AutoHuntCore.SelectNearestFriendlyCity(cities, false)
            local seaBest  = AutoHuntCore.SelectNearestFriendlyCity(cities, true)
            return (landBest ~= nil and landBest.cityID == 2)
                and (seaBest ~= nil and seaBest.cityID == 3)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void DecideUnitActionClearsEmptyAlienNestImmediatelyInExterminationMode()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local action = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = true,
                myHP = 90,
                maxMoves = 2,
                isRetreating = false,
                nearestCity = { cityID = 2, x = 1, y = 1, distance = 10 },
                emptyNests = {
                    { x = 5, y = 5, distance = 1 }
                },
                targets = {
                    { unitID = 50, plotX = 8, plotY = 8, currentHP = 60, distance = 4, canAttackNow = false,
                      eval = { canWin = true, isKill = false, expectedDamageTaken = 0, expectedDamageDealt = 30 } }
                },
                exploreTarget = { x = 15, y = 15, distance = 12 }
            })
            return action.kind == 'CLEAR_NEST' and action.x == 5 and action.y == 5
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void DecideUnitActionRetreatsToNearestCityWhenAllPossibleAttacksLoseAndHealsUntilRecovered()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local retreatAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = false,
                myHP = 70,
                maxMoves = 2,
                isRetreating = false,
                nearestCity = { cityID = 7, x = 14, y = 9, distance = 5 },
                emptyNests = {},
                targets = {
                    { unitID = 99, plotX = 18, plotY = 9, currentHP = 100, distance = 1, canAttackNow = true,
                      eval = { canWin = false, isKill = false, expectedDamageTaken = 55, expectedDamageDealt = 18 } }
                },
                exploreTarget = { x = 25, y = 25, distance = 10 }
            })
            local healAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = false,
                myHP = 60,
                maxMoves = 2,
                isRetreating = true,
                nearestCity = { cityID = 7, x = 14, y = 9, distance = 1 },
                emptyNests = {},
                targets = {},
                exploreTarget = { x = 25, y = 25, distance = 10 }
            })
            local resumedAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = false,
                myHP = 85,
                maxMoves = 2,
                isRetreating = true,
                nearestCity = { cityID = 7, x = 14, y = 9, distance = 1 },
                emptyNests = {},
                targets = {},
                exploreTarget = { x = 25, y = 25, distance = 10 }
            })
            return (retreatAction.kind == 'RETREAT_TO_CITY' and retreatAction.x == 14 and retreatAction.y == 9)
                and (healAction.kind == 'HEAL')
                and (resumedAction.kind == 'EXPLORE' and resumedAction.x == 25 and resumedAction.y == 25)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void DecideUnitActionUsesRangedAttackForRangedUnitsAndMeleeAttackForMeleeUnits()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local rangedAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = true,
                myHP = 100,
                maxMoves = 2,
                isRetreating = false,
                nearestCity = { cityID = 1, x = 1, y = 1, distance = 5 },
                emptyNests = {},
                targets = {
                    { unitID = 11, plotX = 6, plotY = 6, currentHP = 40, distance = 2, canAttackNow = true,
                      eval = { canWin = true, isKill = true, expectedDamageTaken = 0, expectedDamageDealt = 45 } }
                }
            })
            local meleeAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_WAR',
                isRanged = false,
                myHP = 100,
                maxMoves = 2,
                isRetreating = false,
                nearestCity = { cityID = 1, x = 1, y = 1, distance = 5 },
                emptyNests = {},
                targets = {
                    { unitID = 12, plotX = 5, plotY = 5, currentHP = 50, distance = 1, canAttackNow = true,
                      eval = { canWin = true, isKill = false, expectedDamageTaken = 15, expectedDamageDealt = 35 } }
                }
            })
            return (rangedAction.kind == 'ATTACK_RANGED' and rangedAction.target.unitID == 11)
                and (meleeAction.kind == 'ATTACK_MELEE' and meleeAction.target.unitID == 12)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void DecideUnitActionPillagesAlienNestWhenStandingOnOneInExterminationModeOnly()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local extermAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_ALIENS',
                isRanged = true,
                myHP = 90,
                maxMoves = 2,
                isRetreating = false,
                standingOnAlienNest = true,
                nearestCity = { cityID = 1, x = 0, y = 0, distance = 10 },
                emptyNests = { { x = 20, y = 20, distance = 5 } },
                targets = {},
                exploreTarget = { x = 25, y = 25, distance = 8 }
            })
            local warAction = AutoHuntCore.DecideUnitAction({
                mode = 'HUNT_WAR',
                isRanged = true,
                myHP = 90,
                maxMoves = 2,
                isRetreating = false,
                standingOnAlienNest = true,
                nearestCity = { cityID = 1, x = 0, y = 0, distance = 10 },
                emptyNests = {},
                targets = {},
                exploreTarget = { x = 25, y = 25, distance = 8 }
            })
            return (extermAction.kind == 'PILLAGE_NEST') and (warAction.kind == 'EXPLORE')
        ");
        Assert.True(result.Boolean);
    }
}
