-------------------------------------------------------------------------------
-- AutoHunt.lua
--
-- Purpose:
--   Thin CivBE engine adapter for autonomous combat modes:
--   - HUNT_ALIENS ("Eksterminacja"): hunt Aliens, clear empty Alien Nests
--     (land & ocean), and explore unrevealed territory.
--   - HUNT_WAR ("Autoatak (Wojna)"): hunt civilizations at war without
--     trespassing neutral borders or attacking Aliens.
--   Retreats to the nearest friendly city and heals when all fights lose.
--
-- Inputs:
--   CivBE globals: GameEvents, Events, LuaEvents, Players, Teams, Map,
--   GameInfo, GameDefines, Game, DomainTypes, MissionTypes, ActivityTypes.
--
-- Guarantees:
--   - Single listener registration per Lua context.
--   - Never triggers UI rebuilds from inside UnitSetXY.
--   - Never picks destinations inside closed neutral civilization borders.
--   - Manual movement by the player automatically cancels Auto-Hunt mode.
-------------------------------------------------------------------------------

if AutoHuntCore == nil and type(include) == "function" then
	include("AutoHuntCore")
end
if TacticalStateStore == nil and type(include) == "function" then
	pcall(include, "TacticalStateStore")
end

if g_AutoHuntRegistered then
	return
end
g_AutoHuntRegistered = true

local MIN_SURVIVE_HP = 15
local VARIANCE_MULTIPLIER = 1.25
local HEAL_RESUME_HP = 80
local RANGED_DANGER_HP = 35
local DEFAULT_MOVE_DENOMINATOR = 60
local MAX_SUBSTEPS_PER_TURN = 4

local g_registry = AutoHuntCore.CreateModeRegistry()
local g_isExecutingAutoHunt = false
local g_actedThisTurn = {}
local g_hydratedPlayers = {}

local function isCallable(value)
	if type(value) == "function" then
		return true
	end
	if type(value) == "table" then
		local mt = getmetatable(value)
		return mt ~= nil and type(mt.__call) == "function"
	end
	return false
end

local function persistPlayerState(playerID)
	if TacticalStateStore == nil or type(TacticalStateStore.SaveSection) ~= "function" then
		return
	end
	TacticalStateStore.SaveSection(playerID, "AH", g_registry.ExportEntries(playerID))
end

local function makeTurnKey(playerID, unitID)
	return tostring(playerID) .. ":" .. tostring(unitID)
end

local function clearActedForPlayer(playerID)
	local prefix = tostring(playerID) .. ":"
	for k in pairs(g_actedThisTurn) do
		if string.sub(k, 1, #prefix) == prefix then
			g_actedThisTurn[k] = nil
		end
	end
end

local function isEligibleCombatUnit(unit)
	if unit == nil or unit:IsDead() or unit:IsDelayedDeath() or unit:GetCurrHitPoints() <= 0 then
		return false
	end
	if not unit:IsCombatUnit() then
		return false
	end
	if DomainTypes ~= nil and unit:GetDomainType() == DomainTypes.DOMAIN_AIR then
		return false
	end
	if type(unit.IsOrbitalUnit) == "function" and unit:IsOrbitalUnit() then
		return false
	end
	if type(unit.IsInOrbit) == "function" and unit:IsInOrbit() then
		return false
	end
	return true
end

local function isAlienNestPlot(plot)
	if plot == nil then
		return false
	end
	if type(plot.HasAlienNest) == "function" then
		local ok, val = pcall(function() return plot:HasAlienNest() end)
		if ok and val == true then
			return true
		end
	end
	if GameInfo == nil or GameInfo.Improvements == nil then
		return false
	end
	local impID = plot:GetImprovementType()
	if impID == nil or impID == -1 then
		return false
	end
	local imp = GameInfo.Improvements[impID]
	return imp ~= nil and (imp.AlienNest == true or imp.AlienNest == 1)
end

local function isTerritoryAllowed(ownerID, ownerTeamID, ownerTeam, plot)
	local plotOwner = plot:GetOwner()
	if plotOwner == nil or plotOwner == -1 or plotOwner == ownerID then
		return true
	end
	local otherPlayer = Players[plotOwner]
	if otherPlayer == nil or otherPlayer:IsAlien() then
		return true
	end
	local otherTeamID = otherPlayer:GetTeam()
	if ownerTeam ~= nil and ownerTeam:IsAtWar(otherTeamID) then
		return true
	end
	local otherTeam = Teams[otherTeamID]
	if otherTeam ~= nil and type(otherTeam.IsAllowsOpenBordersToTeam) == "function"
		and otherTeam:IsAllowsOpenBordersToTeam(ownerTeamID) then
		return true
	end
	return false
end

local function canTeamEmbark(ownerTeam)
	if ownerTeam == nil or type(ownerTeam.IsHasTech) ~= "function" then
		return false
	end
	if GameInfo == nil or not isCallable(GameInfo.Technologies) then
		return false
	end
	local hasEmbark = false
	pcall(function()
		for tech in GameInfo.Technologies() do
			if (tech.AllowsEmbarking == true or tech.AllowsEmbarking == 1) and ownerTeam:IsHasTech(tech.ID) then
				hasEmbark = true
				break
			end
		end
	end)
	return hasEmbark
end

local function isPlotPassableForUnit(ownerID, ownerTeamID, ownerTeam, unit, plot, canLandEmbark, fromArea)
	if plot == nil or plot:IsImpassable() then
		return false
	end
	if not isTerritoryAllowed(ownerID, ownerTeamID, ownerTeam, plot) then
		return false
	end

	local domain = unit:GetDomainType()
	if domain == DomainTypes.DOMAIN_SEA then
		return plot:IsWater() or (plot:IsCity() and plot:GetOwner() == ownerID)
	end
	if domain == DomainTypes.DOMAIN_LAND then
		if plot:IsWater() then
			return canLandEmbark == true
		end
		if not canLandEmbark and fromArea ~= nil and type(plot.GetArea) == "function" and plot:GetArea() ~= fromArea then
			return false
		end
		return true
	end
	-- DOMAIN_HOVER and other amphibious domains can traverse land and water.
	return true
end

local function findNearestFriendlyCity(player, unit)
	local ux, uy = unit:GetX(), unit:GetY()
	local isSea = (unit:GetDomainType() == DomainTypes.DOMAIN_SEA)
	local cities = {}

	for city in player:Cities() do
		local cx, cy = city:GetX(), city:GetY()
		local cPlot = (type(city.Plot) == "function") and city:Plot() or Map.GetPlot(cx, cy)
		local reachableBySea = (type(city.IsCoastal) == "function" and city:IsCoastal())
			or (cPlot ~= nil and cPlot:IsWater())
		table.insert(cities, {
			cityID = city:GetID(),
			x = cx,
			y = cy,
			distance = Map.PlotDistance(ux, uy, cx, cy),
			isReachableBySea = reachableBySea
		})
	end

	if #cities == 0 and type(player.GetCapitalCity) == "function" then
		local cap = player:GetCapitalCity()
		if cap ~= nil then
			local cx, cy = cap:GetX(), cap:GetY()
			table.insert(cities, {
				cityID = cap:GetID(),
				x = cx,
				y = cy,
				distance = Map.PlotDistance(ux, uy, cx, cy),
				isReachableBySea = true
			})
		end
	end

	return AutoHuntCore.SelectNearestFriendlyCity(cities, isSea)
end

local function isTargetEligibleUnit(targetUnit)
	if targetUnit == nil or targetUnit:IsDead() or targetUnit:IsDelayedDeath() or targetUnit:GetCurrHitPoints() <= 0 then
		return false
	end
	if DomainTypes ~= nil and targetUnit:GetDomainType() == DomainTypes.DOMAIN_AIR then
		return false
	end
	if type(targetUnit.IsOrbitalUnit) == "function" and targetUnit:IsOrbitalUnit() then
		return false
	end
	if type(targetUnit.IsInOrbit) == "function" and targetUnit:IsInOrbit() then
		return false
	end
	return true
end

local function evaluateTargetOnPlot(unit, fromPlot, targetPlot, targetUnit, dist, moveSteps)
	local isRanged = unit:IsRanged()
	local px, py = targetPlot:GetX(), targetPlot:GetY()
	local expectedDealt = 0
	local expectedTaken = 0
	local canAttackNow = false

	if isRanged then
		expectedDealt = unit:GetRangeCombatDamageVsUnit(targetUnit, false) or 0
		expectedTaken = 0
		canAttackNow = (not unit:IsOutOfAttacks()) and unit:CanRangeStrikeAt(px, py, false, true)
	else
		local myStr = unit:GetMaxAttackStrength(fromPlot, targetPlot, targetUnit) or 0
		local theirStr = targetUnit:GetMaxDefenseStrength(targetPlot, unit) or 0
		if myStr > 0 then
			expectedDealt = unit:GetCombatDamage(myStr, theirStr, unit:GetDamage(), false, false, false) or 0
			expectedTaken = targetUnit:GetCombatDamage(theirStr, myStr, targetUnit:GetDamage(), false, false, false) or 0
		end
		canAttackNow = (not unit:IsOutOfAttacks()) and (dist <= moveSteps)
	end

	local eval = AutoHuntCore.EvaluateAttack({
		isRanged = isRanged,
		myHP = unit:GetCurrHitPoints(),
		targetHP = targetUnit:GetCurrHitPoints(),
		expectedDamageDealt = expectedDealt,
		expectedDamageTaken = expectedTaken,
		minSurviveHP = MIN_SURVIVE_HP,
		varianceMultiplier = VARIANCE_MULTIPLIER
	})

	return {
		unitID = targetUnit:GetID(),
		unit = targetUnit,
		plotX = px,
		plotY = py,
		currentHP = targetUnit:GetCurrHitPoints(),
		distance = dist,
		canAttackNow = canAttackNow,
		eval = eval
	}
end

local function hasUnrevealedNeighbor(plotX, plotY, ownerTeamID)
	for dx = -1, 1 do
		for dy = -1, 1 do
			if dx ~= 0 or dy ~= 0 then
				local adj = Map.GetPlotXY(plotX, plotY, dx, dy)
				if adj ~= nil and not adj:IsRevealed(ownerTeamID) then
					return true
				end
			end
		end
	end
	return false
end

local function findBestAdjacentStepToward(ownerID, ownerTeamID, ownerTeam, unit, targetX, targetY, canLandEmbark, fromArea)
	local ux, uy = unit:GetX(), unit:GetY()
	local best = nil
	local seen = {}

	for dx = -1, 1 do
		for dy = -1, 1 do
			if dx ~= 0 or dy ~= 0 then
				local adj = Map.GetPlotXY(ux, uy, dx, dy)
				if adj ~= nil then
					local ax, ay = adj:GetX(), adj:GetY()
					local key = tostring(ax) .. "," .. tostring(ay)
					if not seen[key] and Map.PlotDistance(ux, uy, ax, ay) == 1 then
						seen[key] = true
						if isPlotPassableForUnit(ownerID, ownerTeamID, ownerTeam, unit, adj, canLandEmbark, fromArea)
							and adj:GetNumUnits() == 0 then
							local dToTarget = Map.PlotDistance(ax, ay, targetX, targetY)
							if best == nil or dToTarget < best.dist then
								best = { x = ax, y = ay, dist = dToTarget }
							end
						end
					end
				end
			end
		end
	end

	return best
end

local function scanMapForUnit(ownerID, ownerTeamID, ownerTeam, unit, mode, canLandEmbark, fromArea)
	local ux, uy = unit:GetX(), unit:GetY()
	local fromPlot = unit:GetPlot()
	local moveDenom = (GameDefines ~= nil and GameDefines.MOVE_DENOMINATOR) or DEFAULT_MOVE_DENOMINATOR
	local moveSteps = math.max(1, math.floor((unit:GetMoves() or 0) / math.max(1, moveDenom)))
	local isRanged = unit:IsRanged()
	local unitDomain = unit:GetDomainType()

	local targets = {}
	local emptyNests = {}
	local bestFrontier = nil
	local bestWarCity = nil

	local numPlots = Map.GetNumPlots()
	for idx = 0, numPlots - 1 do
		local plot = Map.GetPlotByIndex(idx)
		if plot ~= nil and plot:IsRevealed(ownerTeamID) then
			local px, py = plot:GetX(), plot:GetY()
			local dist = Map.PlotDistance(ux, uy, px, py)
			local passable = isPlotPassableForUnit(ownerID, ownerTeamID, ownerTeam, unit, plot, canLandEmbark, fromArea)

			local canClearNest = (not plot:IsWater()) or (unitDomain ~= DomainTypes.DOMAIN_LAND)
			if mode == AutoHuntCore.Modes.HUNT_ALIENS and passable and canClearNest and dist >= 1
				and isAlienNestPlot(plot) and plot:GetNumUnits() == 0 then
				table.insert(emptyNests, { x = px, y = py, distance = dist })
			end

			if dist >= 1 and plot:IsVisible(ownerTeamID) and (isRanged or passable) then
				local numUnits = plot:GetNumUnits()
				for i = 0, numUnits - 1 do
					local cand = plot:GetUnit(i)
					if isTargetEligibleUnit(cand) then
						local cOwnerID = cand:GetOwner()
						local cOwner = Players[cOwnerID]
						local matches = AutoHuntCore.IsTargetMatchingMode(mode, {
							ownerID = ownerID,
							targetOwnerID = cOwnerID,
							isAtWar = (ownerTeam ~= nil and ownerTeam:IsAtWar(cand:GetTeam())),
							targetIsAlien = (cOwner ~= nil and cOwner:IsAlien())
						})
						if matches then
							table.insert(targets, evaluateTargetOnPlot(unit, fromPlot, plot, cand, dist, moveSteps))
						end
					end
				end
			end

			if mode == AutoHuntCore.Modes.HUNT_WAR and dist >= 1 and plot:IsCity() then
				local cOwnerID = plot:GetOwner()
				local cOwner = Players[cOwnerID]
				if cOwner ~= nil and not cOwner:IsAlien() and ownerTeam ~= nil and ownerTeam:IsAtWar(cOwner:GetTeam()) then
					if bestWarCity == nil or dist < bestWarCity.distance then
						bestWarCity = { x = px, y = py, distance = dist }
					end
				end
			end

			if passable and dist >= 1 and hasUnrevealedNeighbor(px, py, ownerTeamID) then
				if bestFrontier == nil or dist < bestFrontier.distance then
					bestFrontier = { x = px, y = py, distance = dist }
				end
			end
		end
	end

	local exploreTarget = (mode == AutoHuntCore.Modes.HUNT_WAR and bestWarCity ~= nil) and bestWarCity or bestFrontier
	return targets, emptyNests, exploreTarget
end

local function putAutoHuntUnitToRest(unit)
	if unit == nil or unit:IsDead() or unit:IsDelayedDeath() then
		return
	end
	if (unit:GetMoves() or 0) <= 0 then
		return
	end
	if ActivityTypes == nil or unit:GetActivityType() ~= ActivityTypes.ACTIVITY_AWAKE then
		return
	end
	if MissionTypes ~= nil and MissionTypes.MISSION_SLEEP ~= nil then
		pcall(function() unit:PushMission(MissionTypes.MISSION_SLEEP) end)
	end
	if (unit:GetMoves() or 0) > 0 and unit:GetActivityType() == ActivityTypes.ACTIVITY_AWAKE
		and MissionTypes ~= nil and MissionTypes.MISSION_SKIP ~= nil then
		pcall(function() unit:PushMission(MissionTypes.MISSION_SKIP) end)
	end
	if (unit:GetMoves() or 0) > 0 and unit:GetActivityType() == ActivityTypes.ACTIVITY_AWAKE
		and type(unit.FinishMoves) == "function" then
		pcall(function() unit:FinishMoves() end)
	end
end

local function isUnitNeedingRangedSetUp(unit)
	return unit:IsRanged()
		and type(unit.IsMustSetUpToRangedAttack) == "function" and unit:IsMustSetUpToRangedAttack() == true
		and type(unit.IsSetUpForRangedAttack) == "function" and unit:IsSetUpForRangedAttack() == false
		and not unit:IsOutOfAttacks()
		and (unit:GetMoves() or 0) > 0
end

local function hasWinnableTargetInRange(targets, maxRange)
	if targets == nil or maxRange == nil or maxRange <= 0 then
		return false
	end
	for _, t in ipairs(targets) do
		if t.distance <= maxRange and t.eval ~= nil and t.eval.canWin then
			return true
		end
	end
	return false
end

local function executeActionForUnit(ownerID, player, unit, mode)
	if not isEligibleCombatUnit(unit) then
		g_registry.SetMode(ownerID, unit:GetID(), AutoHuntCore.Modes.NONE)
		return
	end
	if (unit:GetMoves() or 0) <= 0 then
		return
	end

	local ownerTeamID = player:GetTeam()
	local ownerTeam = Teams[ownerTeamID]
	local moveDenom = (GameDefines ~= nil and GameDefines.MOVE_DENOMINATOR) or DEFAULT_MOVE_DENOMINATOR
	local maxMoveSteps = math.max(1, math.floor((unit:MaxMoves() or moveDenom) / math.max(1, moveDenom)))
	local unitRange = (type(unit.Range) == "function" and unit:Range()) or 0

	local turnStartX, turnStartY = unit:GetX(), unit:GetY()
	local turnStartMoves = unit:GetMoves() or 0
	local lastActionKind = "NONE"
	local lastTargetX, lastTargetY = turnStartX, turnStartY

	for _ = 1, MAX_SUBSTEPS_PER_TURN do
		if not isEligibleCombatUnit(unit) or (unit:GetMoves() or 0) <= 0 then
			break
		end

		local fromPlot = unit:GetPlot()
		local fromArea = (fromPlot ~= nil and type(fromPlot.GetArea) == "function") and fromPlot:GetArea() or nil
		local canLandEmbark = canTeamEmbark(ownerTeam)
			or (type(unit.IsEmbarked) == "function" and unit:IsEmbarked() == true)
		local targets, emptyNests, exploreTarget = scanMapForUnit(ownerID, ownerTeamID, ownerTeam, unit, mode, canLandEmbark, fromArea)
		local nearestCity = findNearestFriendlyCity(player, unit)

		local action = AutoHuntCore.DecideUnitAction({
			mode = mode,
			isRanged = unit:IsRanged(),
			myHP = unit:GetCurrHitPoints(),
			maxMoves = maxMoveSteps,
			isRetreating = g_registry.IsRetreating(ownerID, unit:GetID()),
			standingOnAlienNest = (mode == AutoHuntCore.Modes.HUNT_ALIENS and fromPlot ~= nil and isAlienNestPlot(fromPlot)),
			healResumeHP = HEAL_RESUME_HP,
			rangedDangerHP = RANGED_DANGER_HP,
			nearestCity = nearestCity,
			emptyNests = emptyNests,
			targets = targets,
			exploreTarget = exploreTarget
		})

		local wasRetreating = g_registry.IsRetreating(ownerID, unit:GetID())
		local nowRetreating = (action.kind == "RETREAT_TO_CITY" or action.kind == "HEAL")
		g_registry.SetRetreating(ownerID, unit:GetID(), nowRetreating)
		if wasRetreating ~= nowRetreating then
			persistPlayerState(ownerID)
		end

		-- Siege/Artillery units (PROMOTION_MUST_SET_UP) must deploy before CanRangeStrikeAt returns true.
		if action.kind == "MOVE_TO_TARGET" and isUnitNeedingRangedSetUp(unit)
			and hasWinnableTargetInRange(targets, unitRange)
			and MissionTypes ~= nil and MissionTypes.MISSION_SET_UP_FOR_RANGED_ATTACK ~= nil then
			local prevMoves = unit:GetMoves() or 0
			pcall(function() unit:PushMission(MissionTypes.MISSION_SET_UP_FOR_RANGED_ATTACK) end)
			lastActionKind = "SET_UP"
			lastTargetX, lastTargetY = unit:GetX(), unit:GetY()
			local nowSetUp = (type(unit.IsSetUpForRangedAttack) == "function" and unit:IsSetUpForRangedAttack() == true)
			if not nowSetUp and (unit:GetMoves() or 0) >= prevMoves then
				break
			end
		elseif action.kind == "PILLAGE_NEST" then
			local prevMoves = unit:GetMoves() or 0
			lastActionKind = "PILLAGE_NEST"
			lastTargetX, lastTargetY = unit:GetX(), unit:GetY()
			if MissionTypes ~= nil and MissionTypes.MISSION_PILLAGE ~= nil then
				pcall(function() unit:PushMission(MissionTypes.MISSION_PILLAGE) end)
			end
			local curPlot = unit:GetPlot()
			local stillOnNest = (curPlot ~= nil and isAlienNestPlot(curPlot))
			if stillOnNest and (unit:GetMoves() or 0) >= prevMoves then
				break
			end
		elseif action.kind == "ATTACK_RANGED" and action.target ~= nil then
			lastActionKind = action.kind
			lastTargetX, lastTargetY = action.target.plotX, action.target.plotY
			pcall(function() unit:RangeStrike(lastTargetX, lastTargetY) end)
			break
		elseif action.kind == "ATTACK_MELEE" and action.target ~= nil then
			lastActionKind = action.kind
			lastTargetX, lastTargetY = action.target.plotX, action.target.plotY
			pcall(function() unit:PushMission(MissionTypes.MISSION_MOVE_TO, lastTargetX, lastTargetY) end)
			if not unit:IsDead() and not unit:IsDelayedDeath()
				and ActivityTypes ~= nil and ActivityTypes.ACTIVITY_MISSION ~= nil
				and unit:GetActivityType() == ActivityTypes.ACTIVITY_MISSION
				and type(unit.PopMission) == "function" then
				pcall(function() unit:PopMission() end)
			end
			break
		elseif action.kind == "CLEAR_NEST" or action.kind == "MOVE_TO_TARGET" or action.kind == "RETREAT_TO_CITY" or action.kind == "EXPLORE" then
			local stepStartX, stepStartY = unit:GetX(), unit:GetY()
			local stepStartMoves = unit:GetMoves() or 0
			lastActionKind = action.kind
			lastTargetX, lastTargetY = action.x, action.y

			pcall(function() unit:PushMission(MissionTypes.MISSION_MOVE_TO, lastTargetX, lastTargetY) end)
			if not unit:IsDead() and not unit:IsDelayedDeath()
				and unit:GetX() == stepStartX and unit:GetY() == stepStartY and (unit:GetMoves() or 0) >= stepStartMoves then
				local step = findBestAdjacentStepToward(ownerID, ownerTeamID, ownerTeam, unit, lastTargetX, lastTargetY, canLandEmbark, fromArea)
				if step ~= nil then
					pcall(function() unit:PushMission(MissionTypes.MISSION_MOVE_TO, step.x, step.y) end)
				end
			end

			if not unit:IsDead() and not unit:IsDelayedDeath()
				and ActivityTypes ~= nil and ActivityTypes.ACTIVITY_MISSION ~= nil
				and unit:GetActivityType() == ActivityTypes.ACTIVITY_MISSION
				and type(unit.PopMission) == "function" then
				pcall(function() unit:PopMission() end)
			end

			local madeProgress = (not unit:IsDead() and not unit:IsDelayedDeath())
				and (unit:GetX() ~= stepStartX or unit:GetY() ~= stepStartY or (unit:GetMoves() or 0) < stepStartMoves)
			if not madeProgress then
				break
			end
		elseif action.kind == "HEAL" then
			if MissionTypes ~= nil and MissionTypes.MISSION_HEAL ~= nil then
				pcall(function() unit:PushMission(MissionTypes.MISSION_HEAL) end)
			end
			print(string.format("[AutoHunt] %s HEAL: unit=%d at (%d,%d) moves=%d->%d act=%d",
				mode, unit:GetID(), turnStartX, turnStartY, turnStartMoves, unit:GetMoves() or 0, unit:GetActivityType() or -1))
			return
		else
			lastActionKind = "NONE"
			break
		end
	end

	-- Ensure no Auto-Hunt unit (including fortifiable infantry/artillery that reject MISSION_SLEEP) ever blocks End Turn.
	putAutoHuntUnitToRest(unit)

	if not unit:IsDead() and not unit:IsDelayedDeath() then
		print(string.format("[AutoHunt] %s %s: unit=%d (%d,%d)->(%d,%d) target=(%d,%d) moves=%d->%d act=%d",
			mode, tostring(lastActionKind), unit:GetID(), turnStartX, turnStartY, unit:GetX(), unit:GetY(),
			lastTargetX, lastTargetY, turnStartMoves, unit:GetMoves() or 0, unit:GetActivityType() or -1))
	end
end

local function runAutoHuntStepForUnit(playerID, unitID)
	local player = Players[playerID]
	if player == nil or not player:IsAlive() then
		return
	end
	local unit = player:GetUnitByID(unitID)
	local mode = g_registry.GetMode(playerID, unitID)
	if unit == nil or mode == AutoHuntCore.Modes.NONE then
		return
	end

	g_isExecutingAutoHunt = true
	local ok, err = pcall(executeActionForUnit, playerID, player, unit, mode)
	g_isExecutingAutoHunt = false
	if not ok then
		print("[AutoHunt] Error executing step: " .. tostring(err))
	end
end

local function ensureHydrated(playerID)
	if playerID == nil or g_hydratedPlayers[playerID] then
		return
	end
	if Players == nil or Players[playerID] == nil then
		return
	end
	g_hydratedPlayers[playerID] = true

	if TacticalStateStore == nil or type(TacticalStateStore.LoadSection) ~= "function" then
		return
	end
	local saved = TacticalStateStore.LoadSection(playerID, "AH")
	if type(saved) ~= "table" or next(saved) == nil then
		return
	end

	local player = Players[playerID]
	local pruned = {}
	local restoredCount = 0
	local droppedCount = 0
	for unitID, entry in pairs(saved) do
		local unit = (type(player.GetUnitByID) == "function") and player:GetUnitByID(unitID) or nil
		if unit ~= nil and isEligibleCombatUnit(unit) then
			pruned[unitID] = entry
			restoredCount = restoredCount + 1
		else
			droppedCount = droppedCount + 1
		end
	end

	g_registry.ImportEntries(playerID, pruned)
	if droppedCount > 0 then
		persistPlayerState(playerID)
	end
	if restoredCount > 0 then
		print(string.format("[AutoHunt] Restored %d units for player=%d (pruned=%d)", restoredCount, playerID, droppedCount))
		if Events ~= nil and Events.SerialEventUnitInfoDirty ~= nil and type(Events.SerialEventUnitInfoDirty.Fire) == "function" then
			pcall(function() Events.SerialEventUnitInfoDirty.Fire() end)
		end
	end
end

local function OnToggleMode(playerID, unitID, requestedMode)
	ensureHydrated(playerID)
	local player = Players[playerID]
	local unit = (player ~= nil) and player:GetUnitByID(unitID) or nil
	if unit == nil or not isEligibleCombatUnit(unit) then
		g_registry.SetMode(playerID, unitID, AutoHuntCore.Modes.NONE)
		persistPlayerState(playerID)
		return
	end

	local newMode = g_registry.ToggleMode(playerID, unitID, requestedMode)
	persistPlayerState(playerID)
	print(string.format("[AutoHunt] Mode=%s for player=%d unit=%d", tostring(newMode), playerID, unitID))
	if newMode ~= AutoHuntCore.Modes.NONE then
		g_actedThisTurn[makeTurnKey(playerID, unitID)] = true
		runAutoHuntStepForUnit(playerID, unitID)
	end
end

local function OnQueryMode(playerID, unitID, outBox)
	if outBox == nil then
		return
	end
	ensureHydrated(playerID)
	local player = Players[playerID]
	local unit = (player ~= nil) and player:GetUnitByID(unitID) or nil
	if unit == nil or not isEligibleCombatUnit(unit) then
		outBox.mode = AutoHuntCore.Modes.NONE
		return
	end
	outBox.mode = g_registry.GetMode(playerID, unitID)
end

local function processAutoHuntUnitsForPlayerTurn(playerID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil or not player:IsAlive() then
		return
	end

	local unitIDs = {}
	for unit in player:Units() do
		local unitID = unit:GetID()
		if g_registry.GetMode(playerID, unitID) ~= AutoHuntCore.Modes.NONE then
			table.insert(unitIDs, unitID)
		end
	end

	local changed = false
	for _, unitID in ipairs(unitIDs) do
		local unit = player:GetUnitByID(unitID)
		if unit == nil or not isEligibleCombatUnit(unit) then
			g_registry.SetMode(playerID, unitID, AutoHuntCore.Modes.NONE)
			changed = true
		else
			local key = makeTurnKey(playerID, unitID)
			if not g_actedThisTurn[key] then
				g_actedThisTurn[key] = true
				runAutoHuntStepForUnit(playerID, unitID)
			else
				putAutoHuntUnitToRest(unit)
			end
		end
	end
	if changed then
		persistPlayerState(playerID)
	end
end

local function OnPlayerDoTurn(playerID)
	if Game == nil or playerID ~= Game.GetActivePlayer() then
		return
	end
	clearActedForPlayer(playerID)
	processAutoHuntUnitsForPlayerTurn(playerID)
end

local function OnActivePlayerTurnStart()
	if Game == nil then
		return
	end
	processAutoHuntUnitsForPlayerTurn(Game.GetActivePlayer())
end

local function OnUnitSetXY(movingPlayerID, movingUnitID)
	if g_isExecutingAutoHunt then
		return
	end
	ensureHydrated(movingPlayerID)
	-- Manual player movement cancels Auto-Hunt cleanly.
	if g_registry.GetMode(movingPlayerID, movingUnitID) ~= AutoHuntCore.Modes.NONE then
		g_registry.SetMode(movingPlayerID, movingUnitID, AutoHuntCore.Modes.NONE)
		persistPlayerState(movingPlayerID)
		print(string.format("[AutoHunt] Cancelled by manual move: player=%d unit=%d", movingPlayerID, movingUnitID))
	end
end

local function OnLoadScreenClose()
	if Game ~= nil then
		ensureHydrated(Game.GetActivePlayer())
	end
end

GameEvents.UnitSetXY.Add(OnUnitSetXY)
if GameEvents ~= nil and GameEvents.PlayerDoTurn ~= nil then
	GameEvents.PlayerDoTurn.Add(OnPlayerDoTurn)
end
if Events ~= nil and Events.ActivePlayerTurnStart ~= nil then
	Events.ActivePlayerTurnStart.Add(OnActivePlayerTurnStart)
end
if Events ~= nil and Events.LoadScreenClose ~= nil then
	Events.LoadScreenClose.Add(OnLoadScreenClose)
end
if LuaEvents ~= nil then
	if LuaEvents.AutoHunt_ToggleMode ~= nil then
		LuaEvents.AutoHunt_ToggleMode.Add(OnToggleMode)
	end
	if LuaEvents.AutoHunt_QueryMode ~= nil then
		LuaEvents.AutoHunt_QueryMode.Add(OnQueryMode)
	end
end
if Game ~= nil and Players ~= nil then
	pcall(function() ensureHydrated(Game.GetActivePlayer()) end)
end
print("[AutoHunt] Loaded and registered (Eksterminacja + Autoatak Wojna + Persistence).")
