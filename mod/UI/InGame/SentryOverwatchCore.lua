-------------------------------------------------------------------------------
-- SentryOverwatchCore.lua
--
-- Purpose:
--   Pure functional decision core for reactive ranged Overwatch, persistent
--   Sentry end-of-turn auto-fire, carrier-aware Air Overwatch, and resilience
--   to enemy attacks (Model A: max 1 shot per turn cycle) in CivBE.
--   Zero CivBE engine globals; deterministic and independently unit-testable.
--
-- Inputs:
--   Plain Lua snapshot tables describing diplomacy relations, moving units,
--   defending sentries/aircraft, safety checks, target candidates, and registries.
--
-- Guarantees:
--   - Neutral factions and self-moves are never marked hostile.
--   - War enemies (combat and civilian) and Aliens are eligible targets;
--     dead, orbital, and air targets are always rejected.
--   - Each defending unit fires at most once per turn cycle until reset.
--   - Land/naval sentries woken to ACTIVITY_AWAKE by an enemy attack remain
--     effective Overwatch defenders until moved, manually ordered, or manually attacked.
--   - Air units riding the same carrier keep Air Overwatch when the carrier moves;
--     true rebasing cancels Air Overwatch.
--   - Air strikes require zero visible interceptors (unless allowed) and
--     currentHP - ceil(expectedCounterDamage * varianceMultiplier) >= minRemainingHP.
--   - Target selection is deterministic: lowest HP -> nearest -> lowest unitID.
--   - Fallback damage is always clamped to [1, currentHP] when rawDamage > 0.
-------------------------------------------------------------------------------

SentryOverwatchCore = SentryOverwatchCore or {}

function SentryOverwatchCore.IsHostileTarget(relation)
	if relation == nil then
		return false
	end
	if relation.ownerID == relation.movingPlayerID then
		return false
	end
	return relation.isAtWar == true or relation.movingIsAlien == true
end

function SentryOverwatchCore.IsEligibleMovingTarget(target)
	if target == nil then
		return false
	end
	if target.isDead or target.isDelayedDeath then
		return false
	end
	if (target.currentHP or 0) <= 0 then
		return false
	end
	if target.isOrbital or target.isInOrbit or target.isAir then
		return false
	end
	return true
end

function SentryOverwatchCore.IsEffectiveLandSentry(activityType, sentryActivity, awakeActivity, isRegisteredAtPos)
	if activityType == sentryActivity then
		return true
	end
	return isRegisteredAtPos == true and activityType == awakeActivity
end

function SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(activityType, sentryActivity, awakeActivity, isOutOfAttacks, hasFiredAuto)
	if activityType == sentryActivity then
		return true
	end
	if activityType == awakeActivity then
		return (not isOutOfAttacks) or (hasFiredAuto == true)
	end
	return false
end

function SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(entry, newX, newY, currentTransportID)
	if entry == nil then
		return "CANCEL_REBASE"
	end
	if entry.x == newX and entry.y == newY then
		return "KEEP_SAME_POS"
	end
	local savedTransportID = entry.transportID or -1
	if savedTransportID ~= -1 and currentTransportID == savedTransportID then
		return "UPDATE_CARRIER_POS"
	end
	return "CANCEL_REBASE"
end

function SentryOverwatchCore.IsEligibleDefender(defender, tracker)
	if defender == nil or tracker == nil then
		return false
	end
	if defender.ownerID == defender.movingPlayerID then
		return false
	end
	if not defender.isSentry then
		return false
	end
	if defender.isDead or defender.isDelayedDeath or defender.isEmbarked then
		return false
	end
	if defender.isOrbital or defender.isAir then
		return false
	end
	if defender.isOutOfAttacks or not defender.canRangeStrikeAt then
		return false
	end
	if not defender.isTargetVisible then
		return false
	end
	if tracker.HasFired(defender.ownerID, defender.unitID) then
		return false
	end
	return true
end

function SentryOverwatchCore.IsSafeAirStrike(check)
	if check == nil then
		return false
	end
	local currentHP = check.currentHP or 0
	if currentHP <= 0 then
		return false
	end
	if not check.allowInterceptors and (check.visibleInterceptors or 0) > 0 then
		return false
	end

	local expectedDamage = math.max(0, check.expectedCounterDamage or 0)
	local varianceMultiplier = check.varianceMultiplier or 1.25
	local minRemainingHP = check.minRemainingHP or 15
	local worstCaseDamage = math.ceil(expectedDamage * varianceMultiplier)
	return (currentHP - worstCaseDamage) >= minRemainingHP
end

function SentryOverwatchCore.IsEligibleAirDefender(defender, tracker, airRegistry)
	if defender == nil or tracker == nil or airRegistry == nil then
		return false
	end
	if not defender.isAir or defender.ownerID == defender.movingPlayerID then
		return false
	end
	if defender.isDead or defender.isDelayedDeath or defender.isEmbarked or defender.isOrbital then
		return false
	end
	if defender.isOutOfAttacks or not defender.canRangeStrikeAt or not defender.isTargetVisible then
		return false
	end
	if not airRegistry.IsRegisteredAt(defender.ownerID, defender.unitID, defender.x, defender.y) then
		return false
	end
	if tracker.HasFired(defender.ownerID, defender.unitID) then
		return false
	end
	return SentryOverwatchCore.IsSafeAirStrike(defender.safetyCheck)
end

function SentryOverwatchCore.IsEligibleOrbitalDefender(defender, tracker, orbitalRegistry)
	if defender == nil or tracker == nil or orbitalRegistry == nil then
		return false
	end
	if not defender.isOrbital or not defender.isInOrbit or not defender.isRanged then
		return false
	end
	if defender.ownerID == defender.movingPlayerID then
		return false
	end
	if defender.isDead or defender.isDelayedDeath then
		return false
	end
	if defender.isOutOfAttacks or not defender.canRangeStrikeAt or not defender.isTargetVisible then
		return false
	end
	if not orbitalRegistry.IsRegisteredAt(defender.ownerID, defender.unitID, defender.x, defender.y) then
		return false
	end
	if tracker.HasFired(defender.ownerID, defender.unitID) then
		return false
	end
	return true
end

function SentryOverwatchCore.ComputeFallbackOutcome(rawDamage, currentHP)
	if rawDamage == nil or rawDamage <= 0 or currentHP == nil or currentHP <= 0 then
		return { appliedDamage = 0, isLethal = false }
	end

	local floored = math.floor(rawDamage)
	if floored < 1 then
		floored = 1
	end

	local applied = math.min(floored, currentHP)
	return {
		appliedDamage = applied,
		isLethal = applied >= currentHP
	}
end

local function isBetterCandidate(candidate, best)
	if best == nil then
		return true
	end
	if candidate.currentHP ~= best.currentHP then
		return candidate.currentHP < best.currentHP
	end
	if candidate.distance ~= best.distance then
		return candidate.distance < best.distance
	end
	return candidate.unitID < best.unitID
end

function SentryOverwatchCore.SelectBestTarget(candidates)
	if candidates == nil then
		return nil
	end

	local best = nil
	for _, candidate in ipairs(candidates) do
		if isBetterCandidate(candidate, best) then
			best = candidate
		end
	end
	return best
end

function SentryOverwatchCore.CreateTurnTracker()
	local firedByPlayer = {}

	local function hasFired(playerID, unitID)
		local playerSet = firedByPlayer[playerID]
		return playerSet ~= nil and playerSet[unitID] == true
	end

	local function markFired(playerID, unitID)
		local playerSet = firedByPlayer[playerID]
		if playerSet == nil then
			playerSet = {}
			firedByPlayer[playerID] = playerSet
		end
		playerSet[unitID] = true
	end

	local function resetPlayer(playerID)
		firedByPlayer[playerID] = nil
	end

	local function resetAll()
		firedByPlayer = {}
	end

	return {
		HasFired = hasFired,
		MarkFired = markFired,
		ResetPlayer = resetPlayer,
		ResetAll = resetAll
	}
end

function SentryOverwatchCore.CreatePersistentSentryRegistry()
	local entriesByPlayer = {}

	local function register(playerID, unitID, x, y, transportID)
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			playerMap = {}
			entriesByPlayer[playerID] = playerMap
		end
		playerMap[unitID] = { x = x, y = y, transportID = transportID or -1 }
	end

	local function unregister(playerID, unitID)
		local playerMap = entriesByPlayer[playerID]
		if playerMap ~= nil then
			playerMap[unitID] = nil
		end
	end

	local function getEntry(playerID, unitID)
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			return nil
		end
		return playerMap[unitID]
	end

	local function updatePosition(playerID, unitID, x, y)
		local entry = getEntry(playerID, unitID)
		if entry ~= nil then
			entry.x = x
			entry.y = y
		end
	end

	local function isRegistered(playerID, unitID)
		return getEntry(playerID, unitID) ~= nil
	end

	local function isRegisteredAt(playerID, unitID, x, y)
		local pos = getEntry(playerID, unitID)
		return pos ~= nil and pos.x == x and pos.y == y
	end

	local function exportEntries(playerID)
		local out = {}
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			return out
		end
		for unitID, entry in pairs(playerMap) do
			if entry ~= nil then
				out[unitID] = { x = entry.x, y = entry.y, transportID = entry.transportID or -1 }
			end
		end
		return out
	end

	local function importEntries(playerID, entries)
		entriesByPlayer[playerID] = nil
		if type(entries) ~= "table" then
			return
		end
		for unitID, entry in pairs(entries) do
			if entry ~= nil and entry.x ~= nil and entry.y ~= nil then
				register(playerID, unitID, entry.x, entry.y, entry.transportID or -1)
			end
		end
	end

	return {
		Register = register,
		Unregister = unregister,
		GetEntry = getEntry,
		UpdatePosition = updatePosition,
		IsRegistered = isRegistered,
		IsRegisteredAt = isRegisteredAt,
		ExportEntries = exportEntries,
		ImportEntries = importEntries
	}
end

return SentryOverwatchCore
