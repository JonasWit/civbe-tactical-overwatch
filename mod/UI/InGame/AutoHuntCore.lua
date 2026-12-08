-------------------------------------------------------------------------------
-- AutoHuntCore.lua
--
-- Purpose:
--   Pure functional decision core for autonomous combat modes in CivBE:
--   - HUNT_ALIENS ("Eksterminacja"): hunt Aliens, clear empty Alien Nests,
--     and explore unrevealed territory.
--   - HUNT_WAR ("Autoatak (Wojna)"): hunt civilizations at war, never touching
--     neutral factions or Aliens.
--   Retreats to the nearest friendly city (coastal/aquatic-preferred for naval
--   units) and heals whenever every available fight would be a loss.
--
-- Inputs:
--   Plain Lua snapshot tables; zero CivBE engine globals.
--
-- Guarantees:
--   - Strict mode separation (HUNT_ALIENS vs HUNT_WAR; neutrals always excluded).
--   - Melee attacks require surviving with >= minSurviveHP after variance and
--     either killing the target or dealing >= expectedDamageTaken.
--   - Ranged units always use ATTACK_RANGED against targets, and CLEAR_NEST
--     (move onto tile) only for empty Alien Nests.
--   - Deterministic tie-breaking across all target, nest, and city selections.
-------------------------------------------------------------------------------

AutoHuntCore = AutoHuntCore or {}

AutoHuntCore.Modes = {
	NONE = "NONE",
	HUNT_ALIENS = "HUNT_ALIENS",
	HUNT_WAR = "HUNT_WAR"
}

local DEFAULT_MIN_SURVIVE_HP = 15
local DEFAULT_VARIANCE_MULTIPLIER = 1.25
local DEFAULT_HEAL_RESUME_HP = 80
local DEFAULT_RANGED_DANGER_HP = 35

function AutoHuntCore.IsTargetMatchingMode(mode, relation)
	if relation == nil or relation.ownerID == relation.targetOwnerID then
		return false
	end
	if mode == AutoHuntCore.Modes.HUNT_ALIENS then
		return relation.targetIsAlien == true
	end
	if mode == AutoHuntCore.Modes.HUNT_WAR then
		return relation.isAtWar == true and relation.targetIsAlien ~= true
	end
	return false
end

function AutoHuntCore.EvaluateAttack(battle)
	if battle == nil then
		return { canWin = false, isKill = false, worstCaseTaken = 0, expectedDamageDealt = 0, expectedDamageTaken = 0 }
	end

	local myHP = battle.myHP or 0
	local targetHP = battle.targetHP or 0
	local dealt = math.max(0, battle.expectedDamageDealt or 0)
	local taken = math.max(0, battle.expectedDamageTaken or 0)
	local isKill = (targetHP > 0 and dealt >= targetHP)

	if myHP <= 0 or dealt <= 0 then
		return { canWin = false, isKill = false, worstCaseTaken = taken, expectedDamageDealt = dealt, expectedDamageTaken = taken }
	end

	if battle.isRanged then
		return {
			canWin = true,
			isKill = isKill,
			worstCaseTaken = 0,
			expectedDamageDealt = dealt,
			expectedDamageTaken = 0
		}
	end

	local minSurviveHP = battle.minSurviveHP or DEFAULT_MIN_SURVIVE_HP
	local variance = battle.varianceMultiplier or DEFAULT_VARIANCE_MULTIPLIER
	local worstCaseTaken = math.ceil(taken * variance)
	local survives = (myHP - worstCaseTaken) >= minSurviveHP
	local winsExchange = isKill or (dealt >= taken)

	return {
		canWin = survives and winsExchange,
		isKill = isKill,
		worstCaseTaken = worstCaseTaken,
		expectedDamageDealt = dealt,
		expectedDamageTaken = taken
	}
end

function AutoHuntCore.SelectNearestFriendlyCity(cities, isSeaUnit)
	if cities == nil or #cities == 0 then
		return nil
	end

	local pool = cities
	if isSeaUnit then
		local seaCities = {}
		for _, city in ipairs(cities) do
			if city.isReachableBySea then
				table.insert(seaCities, city)
			end
		end
		if #seaCities > 0 then
			pool = seaCities
		end
	end

	local best = nil
	for _, city in ipairs(pool) do
		if best == nil
			or city.distance < best.distance
			or (city.distance == best.distance and (city.cityID or 0) < (best.cityID or 0)) then
			best = city
		end
	end
	return best
end

local function selectNearestNest(emptyNests)
	if emptyNests == nil or #emptyNests == 0 then
		return nil
	end
	local best = nil
	for _, nest in ipairs(emptyNests) do
		if best == nil
			or nest.distance < best.distance
			or (nest.distance == best.distance and (nest.x < best.x or (nest.x == best.x and nest.y < best.y))) then
			best = nest
		end
	end
	return best
end

local function isBetterImmediateTarget(a, b)
	if b == nil then return true end
	if a.eval.isKill ~= b.eval.isKill then return a.eval.isKill end
	local takenA = a.eval.expectedDamageTaken or 0
	local takenB = b.eval.expectedDamageTaken or 0
	if takenA ~= takenB then return takenA < takenB end
	if a.currentHP ~= b.currentHP then return a.currentHP < b.currentHP end
	if a.distance ~= b.distance then return a.distance < b.distance end
	return a.unitID < b.unitID
end

local function isBetterApproachTarget(a, b)
	if b == nil then return true end
	if a.distance ~= b.distance then return a.distance < b.distance end
	if a.currentHP ~= b.currentHP then return a.currentHP < b.currentHP end
	return a.unitID < b.unitID
end

local function retreatOrHealAction(nearestCity, myHP, healResumeHP)
	if nearestCity == nil then
		if myHP < healResumeHP then
			return { kind = "HEAL" }
		end
		return { kind = "WAIT" }
	end
	if nearestCity.distance <= 1 then
		if myHP < 100 then
			return { kind = "HEAL" }
		end
		return { kind = "WAIT" }
	end
	return { kind = "RETREAT_TO_CITY", x = nearestCity.x, y = nearestCity.y, cityID = nearestCity.cityID }
end

function AutoHuntCore.DecideUnitAction(context)
	if context == nil or context.mode == nil or context.mode == AutoHuntCore.Modes.NONE then
		return { kind = "WAIT" }
	end

	local myHP = context.myHP or 0
	local healResumeHP = context.healResumeHP or DEFAULT_HEAL_RESUME_HP
	local rangedDangerHP = context.rangedDangerHP or DEFAULT_RANGED_DANGER_HP
	local nearestCity = context.nearestCity
	local targets = context.targets or {}
	local emptyNests = (context.mode == AutoHuntCore.Modes.HUNT_ALIENS) and (context.emptyNests or {}) or {}
	local moveSteps = math.max(1, context.maxMoves or 1)

	-- 1. If already retreating to heal, keep retreating/healing until recovered.
	if context.isRetreating and myHP < healResumeHP then
		return retreatOrHealAction(nearestCity, myHP, healResumeHP)
	end

	-- 2. Partition visible matching targets into winning vs losing fights, and detect adjacent threat.
	local bestImmediateWin = nil
	local bestApproachWin = nil
	local hasWinningTarget = false
	local hasLosingTarget = false
	local hasAdjacentEnemy = false

	for _, t in ipairs(targets) do
		if (t.distance or 99) <= 1 then
			hasAdjacentEnemy = true
		end
		if t.eval ~= nil and t.eval.canWin then
			hasWinningTarget = true
			if t.canAttackNow and isBetterImmediateTarget(t, bestImmediateWin) then
				bestImmediateWin = t
			end
			if isBetterApproachTarget(t, bestApproachWin) then
				bestApproachWin = t
			end
		else
			hasLosingTarget = true
		end
	end

	-- 3. Critically wounded ranged unit with enemy right next to it retreats to nearest city.
	if context.isRanged and myHP <= rangedDangerHP and hasAdjacentEnemy then
		return retreatOrHealAction(nearestCity, myHP, healResumeHP)
	end

	-- 3b. Standing directly on an Alien Nest in Extermination mode -> pillage it immediately (required in Rising Tide).
	if context.mode == AutoHuntCore.Modes.HUNT_ALIENS and context.standingOnAlienNest == true then
		return { kind = "PILLAGE_NEST" }
	end

	-- 4. Empty Alien Nest immediately reachable in 1 turn takes priority in Extermination mode.
	local nearestNest = selectNearestNest(emptyNests)
	if nearestNest ~= nil and nearestNest.distance <= moveSteps then
		return { kind = "CLEAR_NEST", x = nearestNest.x, y = nearestNest.y }
	end

	-- 5. Immediately attackable winning target.
	if bestImmediateWin ~= nil then
		local attackKind = context.isRanged and "ATTACK_RANGED" or "ATTACK_MELEE"
		return { kind = attackKind, target = bestImmediateWin }
	end

	-- 6. Approach nearest empty Alien Nest or nearest winning target (prefer nest on tie).
	if nearestNest ~= nil and (bestApproachWin == nil or nearestNest.distance <= bestApproachWin.distance) then
		return { kind = "CLEAR_NEST", x = nearestNest.x, y = nearestNest.y }
	end
	if bestApproachWin ~= nil then
		return { kind = "MOVE_TO_TARGET", x = bestApproachWin.plotX, y = bestApproachWin.plotY, target = bestApproachWin }
	end

	-- 7. Targets exist, but EVERY possible attack ends in a loss -> retreat to nearest friendly city!
	if hasLosingTarget and not hasWinningTarget then
		return retreatOrHealAction(nearestCity, myHP, healResumeHP)
	end

	-- 8. No targets and no nests -> explore frontier / patrol enemy city.
	if context.exploreTarget ~= nil then
		return { kind = "EXPLORE", x = context.exploreTarget.x, y = context.exploreTarget.y }
	end

	return { kind = "WAIT" }
end

function AutoHuntCore.CreateModeRegistry()
	local entriesByPlayer = {}

	local function getEntry(playerID, unitID)
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			return nil
		end
		return playerMap[unitID]
	end

	local function setMode(playerID, unitID, mode)
		if mode == nil or mode == AutoHuntCore.Modes.NONE then
			local playerMap = entriesByPlayer[playerID]
			if playerMap ~= nil then
				playerMap[unitID] = nil
			end
			return AutoHuntCore.Modes.NONE
		end
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			playerMap = {}
			entriesByPlayer[playerID] = playerMap
		end
		playerMap[unitID] = { mode = mode, isRetreating = false }
		return mode
	end

	local function toggleMode(playerID, unitID, mode)
		local existing = getEntry(playerID, unitID)
		if existing ~= nil and existing.mode == mode then
			return setMode(playerID, unitID, AutoHuntCore.Modes.NONE)
		end
		return setMode(playerID, unitID, mode)
	end

	local function getMode(playerID, unitID)
		local entry = getEntry(playerID, unitID)
		return (entry ~= nil) and entry.mode or AutoHuntCore.Modes.NONE
	end

	local function setRetreating(playerID, unitID, flag)
		local entry = getEntry(playerID, unitID)
		if entry ~= nil then
			entry.isRetreating = (flag == true)
		end
	end

	local function isRetreating(playerID, unitID)
		local entry = getEntry(playerID, unitID)
		return entry ~= nil and entry.isRetreating == true
	end

	local function exportEntries(playerID)
		local out = {}
		local playerMap = entriesByPlayer[playerID]
		if playerMap == nil then
			return out
		end
		for unitID, entry in pairs(playerMap) do
			if entry ~= nil and entry.mode ~= nil and entry.mode ~= AutoHuntCore.Modes.NONE then
				out[unitID] = { mode = entry.mode, isRetreating = entry.isRetreating == true }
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
			if entry ~= nil and entry.mode ~= nil and entry.mode ~= AutoHuntCore.Modes.NONE then
				setMode(playerID, unitID, entry.mode)
				setRetreating(playerID, unitID, entry.isRetreating == true)
			end
		end
	end

	return {
		GetEntry = getEntry,
		SetMode = setMode,
		ToggleMode = toggleMode,
		GetMode = getMode,
		SetRetreating = setRetreating,
		IsRetreating = isRetreating,
		ExportEntries = exportEntries,
		ImportEntries = importEntries
	}
end

return AutoHuntCore
