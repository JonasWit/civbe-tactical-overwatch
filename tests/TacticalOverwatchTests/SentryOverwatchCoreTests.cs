using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// Unit tests for the pure functional Lua core (SentryOverwatchCore.lua).
/// </summary>
public sealed class SentryOverwatchCoreTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "SentryOverwatchCore.lua");

    private static Script LoadCore()
    {
        Assert.True(File.Exists(CoreLuaPath), $"Core Lua file not found: {CoreLuaPath}");
        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.DoString(File.ReadAllText(CoreLuaPath));
        return script;
    }

    [Fact]
    public void HostilityCheckAllowsFactionAtWar()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            return SentryOverwatchCore.IsHostileTarget({
                ownerID = 0,
                movingPlayerID = 1,
                isAtWar = true,
                movingIsAlien = false
            })
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void HostilityCheckAllowsAliensEvenWithoutFormalWarFlag()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            return SentryOverwatchCore.IsHostileTarget({
                ownerID = 0,
                movingPlayerID = 21,
                isAtWar = false,
                movingIsAlien = true
            })
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void HostilityCheckRejectsNeutralFactionAndSameOwner()
    {
        var script = LoadCore();
        var neutral = script.DoString(@"
            return SentryOverwatchCore.IsHostileTarget({
                ownerID = 0,
                movingPlayerID = 2,
                isAtWar = false,
                movingIsAlien = false
            })
        ");
        var selfMove = script.DoString(@"
            return SentryOverwatchCore.IsHostileTarget({
                ownerID = 0,
                movingPlayerID = 0,
                isAtWar = true,
                movingIsAlien = true
            })
        ");
        Assert.False(neutral.Boolean);
        Assert.False(selfMove.Boolean);
    }

    [Fact]
    public void MovingTargetEligibilityAllowsCombatAndCivilianLandUnits()
    {
        var script = LoadCore();
        var combat = script.DoString(@"
            return SentryOverwatchCore.IsEligibleMovingTarget({
                isDead = false, isDelayedDeath = false, currentHP = 100,
                isOrbital = false, isInOrbit = false, isAir = false
            })
        ");
        var civilian = script.DoString(@"
            return SentryOverwatchCore.IsEligibleMovingTarget({
                isDead = false, isDelayedDeath = false, currentHP = 100,
                isOrbital = false, isInOrbit = false, isAir = false,
                isCombatUnit = false
            })
        ");
        Assert.True(combat.Boolean);
        Assert.True(civilian.Boolean);
    }

    [Theory]
    [InlineData("isDead = true, isDelayedDeath = false, currentHP = 100, isOrbital = false, isInOrbit = false, isAir = false")]
    [InlineData("isDead = false, isDelayedDeath = true, currentHP = 100, isOrbital = false, isInOrbit = false, isAir = false")]
    [InlineData("isDead = false, isDelayedDeath = false, currentHP = 0, isOrbital = false, isInOrbit = false, isAir = false")]
    [InlineData("isDead = false, isDelayedDeath = false, currentHP = 100, isOrbital = true, isInOrbit = false, isAir = false")]
    [InlineData("isDead = false, isDelayedDeath = false, currentHP = 100, isOrbital = false, isInOrbit = true, isAir = false")]
    [InlineData("isDead = false, isDelayedDeath = false, currentHP = 100, isOrbital = false, isInOrbit = false, isAir = true")]
    public void MovingTargetEligibilityRejectsDeadOrbitalOrAirUnits(string fields)
    {
        var script = LoadCore();
        var result = script.DoString($"return SentryOverwatchCore.IsEligibleMovingTarget({{ {fields} }})");
        Assert.False(result.Boolean);
    }

    [Fact]
    public void DefenderEligibilityRequiresSentryVisibleRangedAndUnusedShot()
    {
        var script = LoadCore();
        var eligible = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            return SentryOverwatchCore.IsEligibleDefender({
                ownerID = 0, unitID = 10, movingPlayerID = 1,
                isSentry = true, isDead = false, isDelayedDeath = false,
                isEmbarked = false, isOrbital = false, isAir = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker)
        ");
        Assert.True(eligible.Boolean);
    }

    [Theory]
    [InlineData("isSentry = false")]
    [InlineData("isDead = true")]
    [InlineData("isDelayedDeath = true")]
    [InlineData("isEmbarked = true")]
    [InlineData("isOrbital = true")]
    [InlineData("isAir = true")]
    [InlineData("isOutOfAttacks = true")]
    [InlineData("canRangeStrikeAt = false")]
    [InlineData("isTargetVisible = false")]
    [InlineData("movingPlayerID = 0")]
    public void DefenderEligibilityRejectsDisqualifiedDefender(string overrideField)
    {
        var script = LoadCore();
        var result = script.DoString($@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local d = {{
                ownerID = 0, unitID = 10, movingPlayerID = 1,
                isSentry = true, isDead = false, isDelayedDeath = false,
                isEmbarked = false, isOrbital = false, isAir = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }}
            d.{overrideField}
            return SentryOverwatchCore.IsEligibleDefender(d, tracker)
        ");
        Assert.False(result.Boolean);
    }

    [Fact]
    public void TurnTrackerLimitsOneShotPerTurnAndResetsOnlyTargetPlayer()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            tracker.MarkFired(0, 10)
            tracker.MarkFired(1, 20)
            local p0Before = tracker.HasFired(0, 10)
            local p1Before = tracker.HasFired(1, 20)
            tracker.ResetPlayer(0)
            local p0After = tracker.HasFired(0, 10)
            local p1After = tracker.HasFired(1, 20)
            return p0Before and p1Before and (not p0After) and p1After
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void FallbackOutcomeClampsDamageToRemainingHitPointsAndDetectsLethalHit()
    {
        var script = LoadCore();
        var nonLethal = script.DoString(@"
            local out = SentryOverwatchCore.ComputeFallbackOutcome(28.7, 100)
            return out.appliedDamage == 28 and out.isLethal == false
        ");
        var lethal = script.DoString(@"
            local out = SentryOverwatchCore.ComputeFallbackOutcome(45, 30)
            return out.appliedDamage == 30 and out.isLethal == true
        ");
        var fractionalMin = script.DoString(@"
            local out = SentryOverwatchCore.ComputeFallbackOutcome(0.4, 50)
            return out.appliedDamage == 1 and out.isLethal == false
        ");
        var zero = script.DoString(@"
            local out = SentryOverwatchCore.ComputeFallbackOutcome(0, 50)
            return out.appliedDamage == 0 and out.isLethal == false
        ");
        Assert.True(nonLethal.Boolean);
        Assert.True(lethal.Boolean);
        Assert.True(fractionalMin.Boolean);
        Assert.True(zero.Boolean);
    }

    [Fact]
    public void SelectBestTargetPrioritizesLowestHitPointsThenNearestThenLowestUnitId()
    {
        var script = LoadCore();
        var empty = script.DoString(@"
            return SentryOverwatchCore.SelectBestTarget({}) == nil
        ");
        var lowestHp = script.DoString(@"
            local best = SentryOverwatchCore.SelectBestTarget({
                { unitID = 10, plotX = 1, plotY = 1, currentHP = 100, distance = 1 },
                { unitID = 20, plotX = 2, plotY = 2, currentHP = 35, distance = 2 },
                { unitID = 30, plotX = 3, plotY = 3, currentHP = 60, distance = 1 }
            })
            return best ~= nil and best.unitID == 20
        ");
        var tieHpPicksNearest = script.DoString(@"
            local best = SentryOverwatchCore.SelectBestTarget({
                { unitID = 10, plotX = 1, plotY = 1, currentHP = 40, distance = 2 },
                { unitID = 25, plotX = 2, plotY = 2, currentHP = 40, distance = 1 }
            })
            return best ~= nil and best.unitID == 25
        ");
        var tieHpAndDistancePicksLowestId = script.DoString(@"
            local best = SentryOverwatchCore.SelectBestTarget({
                { unitID = 50, plotX = 1, plotY = 1, currentHP = 40, distance = 2 },
                { unitID = 12, plotX = 2, plotY = 2, currentHP = 40, distance = 2 }
            })
            return best ~= nil and best.unitID == 12
        ");
        Assert.True(empty.Boolean);
        Assert.True(lowestHp.Boolean);
        Assert.True(tieHpPicksNearest.Boolean);
        Assert.True(tieHpAndDistancePicksLowestId.Boolean);
    }

    [Fact]
    public void PersistentSentryRegistryTracksCoordinatesAndUnregistersCleanly()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 100, 11, 22)
            local atSame = reg.IsRegisteredAt(0, 100, 11, 22)
            local atMoved = reg.IsRegisteredAt(0, 100, 12, 22)
            local isReg = reg.IsRegistered(0, 100)
            reg.Unregister(0, 100)
            local afterUnreg = reg.IsRegistered(0, 100)
            return atSame and (not atMoved) and isReg and (not afterUnreg)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void IsSafeAirStrikeAllowsHealthyJetWithSufficientMargin()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            return SentryOverwatchCore.IsSafeAirStrike({
                currentHP = 100,
                expectedCounterDamage = 20,
                visibleInterceptors = 0,
                minRemainingHP = 15,
                varianceMultiplier = 1.25,
                allowInterceptors = false
            })
        ");
        Assert.True(result.Boolean);
    }

    [Theory]
    [InlineData("currentHP = 35, expectedCounterDamage = 20, visibleInterceptors = 0")]
    [InlineData("currentHP = 20, expectedCounterDamage = 20, visibleInterceptors = 0")]
    [InlineData("currentHP = 100, expectedCounterDamage = 10, visibleInterceptors = 1")]
    [InlineData("currentHP = 0, expectedCounterDamage = 0, visibleInterceptors = 0")]
    [InlineData("currentHP = 14, expectedCounterDamage = 0, visibleInterceptors = 0")]
    public void IsSafeAirStrikeRejectsRiskyLethalOrInterceptedStrike(string fields)
    {
        var script = LoadCore();
        var result = script.DoString($@"
            return SentryOverwatchCore.IsSafeAirStrike({{
                {fields},
                minRemainingHP = 15,
                varianceMultiplier = 1.25,
                allowInterceptors = false
            }})
        ");
        Assert.False(result.Boolean);
    }

    [Fact]
    public void IsEligibleAirDefenderRequiresRegisteredAirUnitSafeAndUnusedShot()
    {
        var script = LoadCore();
        var eligible = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 50, 10, 10)
            return SentryOverwatchCore.IsEligibleAirDefender({
                ownerID = 0, unitID = 50, movingPlayerID = 1,
                x = 10, y = 10,
                isAir = true, isDead = false, isDelayedDeath = false,
                isEmbarked = false, isOrbital = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true,
                safetyCheck = {
                    currentHP = 80, expectedCounterDamage = 20, visibleInterceptors = 0,
                    minRemainingHP = 15, varianceMultiplier = 1.25, allowInterceptors = false
                }
            }, tracker, reg)
        ");
        var unsafeJet = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 50, 10, 10)
            return SentryOverwatchCore.IsEligibleAirDefender({
                ownerID = 0, unitID = 50, movingPlayerID = 1,
                x = 10, y = 10,
                isAir = true, isDead = false, isDelayedDeath = false,
                isEmbarked = false, isOrbital = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true,
                safetyCheck = {
                    currentHP = 30, expectedCounterDamage = 20, visibleInterceptors = 0,
                    minRemainingHP = 15, varianceMultiplier = 1.25, allowInterceptors = false
                }
            }, tracker, reg)
        ");
        var unregistered = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            return SentryOverwatchCore.IsEligibleAirDefender({
                ownerID = 0, unitID = 50, movingPlayerID = 1,
                x = 10, y = 10,
                isAir = true, isDead = false, isDelayedDeath = false,
                isEmbarked = false, isOrbital = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true,
                safetyCheck = {
                    currentHP = 100, expectedCounterDamage = 10, visibleInterceptors = 0,
                    minRemainingHP = 15, varianceMultiplier = 1.25, allowInterceptors = false
                }
            }, tracker, reg)
        ");
        Assert.True(eligible.Boolean);
        Assert.False(unsafeJet.Boolean);
        Assert.False(unregistered.Boolean);
    }

    [Fact]
    public void ShouldKeepAirOverwatchAfterMoveUpdatesOnCarrierMoveAndCancelsOnRebase()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 900, 5, 32, 777)
            local entry = reg.GetEntry(0, 900)
            local samePos = SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(entry, 5, 32, 777)
            local carrierMoved = SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(entry, 5, 30, 777)
            local rebasedToCity = SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(entry, 8, 20, -1)
            local rebasedToOtherCarrier = SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(entry, 8, 20, 888)

            reg.UpdatePosition(0, 900, 5, 30)
            local updatedAtNew = reg.IsRegisteredAt(0, 900, 5, 30)
            local preservedTransport = reg.GetEntry(0, 900).transportID == 777

            return (samePos == 'KEEP_SAME_POS')
                and (carrierMoved == 'UPDATE_CARRIER_POS')
                and (rebasedToCity == 'CANCEL_REBASE')
                and (rebasedToOtherCarrier == 'CANCEL_REBASE')
                and updatedAtNew
                and preservedTransport
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void IsEffectiveLandSentryTreatsAttackedRegisteredSentryAsActive()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local SENTRY, AWAKE, SLEEP = 4, 0, 2
            local normalSentry = SentryOverwatchCore.IsEffectiveLandSentry(SENTRY, SENTRY, AWAKE, false)
            local attackedRegistered = SentryOverwatchCore.IsEffectiveLandSentry(AWAKE, SENTRY, AWAKE, true)
            local awakeUnregistered = SentryOverwatchCore.IsEffectiveLandSentry(AWAKE, SENTRY, AWAKE, false)
            local sleepingRegistered = SentryOverwatchCore.IsEffectiveLandSentry(SLEEP, SENTRY, AWAKE, true)
            return normalSentry and attackedRegistered and (not awakeUnregistered) and (not sleepingRegistered)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void ShouldKeepLandSentryAtTurnEndKeepsSentryAndUnattackedAwakeAndDropsManualOrders()
    {
        var script = LoadCore();
        var result = script.DoString(@"
            local SENTRY, AWAKE, HOLD, SLEEP, HEAL = 4, 0, 1, 2, 3
            local keepSentry = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(SENTRY, SENTRY, AWAKE, false, false)
            local keepAttackedAwake = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(AWAKE, SENTRY, AWAKE, false, false)
            local keepAutoFiredAwake = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(AWAKE, SENTRY, AWAKE, true, true)
            local dropManualAttack = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(AWAKE, SENTRY, AWAKE, true, false)
            local dropHold = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(HOLD, SENTRY, AWAKE, false, false)
            local dropSleep = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(SLEEP, SENTRY, AWAKE, false, false)
            local dropHeal = SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(HEAL, SENTRY, AWAKE, false, false)
            return keepSentry and keepAttackedAwake and keepAutoFiredAwake
                and (not dropManualAttack) and (not dropHold) and (not dropSleep) and (not dropHeal)
        ");
        Assert.True(result.Boolean);
    }

    [Fact]
    public void IsEligibleOrbitalDefenderRequiresInOrbitRegisteredRangedAndUnusedShot()
    {
        var script = LoadCore();
        var eligible = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 800, 12, 14)
            return SentryOverwatchCore.IsEligibleOrbitalDefender({
                ownerID = 0, unitID = 800, movingPlayerID = 1,
                x = 12, y = 14,
                isOrbital = true, isInOrbit = true, isRanged = true,
                isDead = false, isDelayedDeath = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker, reg)
        ");
        var rejectedUnlaunched = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 800, 12, 14)
            return SentryOverwatchCore.IsEligibleOrbitalDefender({
                ownerID = 0, unitID = 800, movingPlayerID = 1,
                x = 12, y = 14,
                isOrbital = true, isInOrbit = false, isRanged = true,
                isDead = false, isDelayedDeath = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker, reg)
        ");
        var rejectedNonRanged = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 800, 12, 14)
            return SentryOverwatchCore.IsEligibleOrbitalDefender({
                ownerID = 0, unitID = 800, movingPlayerID = 1,
                x = 12, y = 14,
                isOrbital = true, isInOrbit = true, isRanged = false,
                isDead = false, isDelayedDeath = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker, reg)
        ");
        var rejectedUnregistered = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            return SentryOverwatchCore.IsEligibleOrbitalDefender({
                ownerID = 0, unitID = 800, movingPlayerID = 1,
                x = 12, y = 14,
                isOrbital = true, isInOrbit = true, isRanged = true,
                isDead = false, isDelayedDeath = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker, reg)
        ");
        var rejectedAlreadyFired = script.DoString(@"
            local tracker = SentryOverwatchCore.CreateTurnTracker()
            local reg = SentryOverwatchCore.CreatePersistentSentryRegistry()
            reg.Register(0, 800, 12, 14)
            tracker.MarkFired(0, 800)
            return SentryOverwatchCore.IsEligibleOrbitalDefender({
                ownerID = 0, unitID = 800, movingPlayerID = 1,
                x = 12, y = 14,
                isOrbital = true, isInOrbit = true, isRanged = true,
                isDead = false, isDelayedDeath = false,
                isOutOfAttacks = false, canRangeStrikeAt = true, isTargetVisible = true
            }, tracker, reg)
        ");
        Assert.True(eligible.Boolean);
        Assert.False(rejectedUnlaunched.Boolean);
        Assert.False(rejectedNonRanged.Boolean);
        Assert.False(rejectedUnregistered.Boolean);
        Assert.False(rejectedAlreadyFired.Boolean);
    }
}
