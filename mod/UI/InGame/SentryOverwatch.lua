-------------------------------------------------------------------------------
-- SentryOverwatch.lua
--
-- Purpose:
--   Thin CivBE engine adapter for persistent reactive ranged Overwatch and
--   survivability-checked Air Overwatch (Model A: max 1 shot per turn cycle).
--   Hooks GameEvents.UnitSetXY, GameEvents.PlayerDoTurn, ActivePlayerTurnStart,
--   ActivePlayerTurnEnd, and LuaEvents for the UnitPanel air toggle button.
--
-- Inputs:
--   CivBE globals: GameEvents, Events, LuaEvents, Players, Teams, Map,
--   ActivityTypes, MissionTypes, DomainTypes, GameDefines, Game, Vector2,
--   ToHexFromGrid, HexToWorld.
--
-- Guarantees:
--   - Single listener registration per Lua context.
--   - Re-entrancy guarded so nested UnitSetXY events cannot recurse.
--   - Never triggers UI rebuilds from inside UnitSetXY (prevents InstanceManager corruption).
--   - Land/naval sentries stay in Overwatch even if attacked by an enemy until
--     manually moved, manually attacked, or given another order (Hold/Sleep/Heal).
--   - Air units aboard a moving carrier keep Air Overwatch with updated position;
--     true rebasing or Intercept cancels Air Overwatch.
-------------------------------------------------------------------------------

if SentryOverwatchCore == nil and type(include) == "function" then
	include("SentryOverwatchCore")
end
if TacticalStateStore == nil and type(include) == "function" then
	pcall(include, "TacticalStateStore")
end

if g_SentryOverwatchRegistered then
	return
end
g_SentryOverwatchRegistered = true

local FALLBACK_RANGED_XP = 2
local AIR_MIN_REMAINING_HP = 15
local AIR_VARIANCE_MULTIPLIER = 1.25
local AIR_ALLOW_INTERCEPTORS = false

local g_turnTracker = SentryOverwatchCore.CreateTurnTracker()
local g_persistentSentries = SentryOverwatchCore.CreatePersistentSentryRegistry()
local g_airOverwatchRegistry = SentryOverwatchCore.CreatePersistentSentryRegistry()
local g_orbitalOverwatchRegistry = SentryOverwatchCore.CreatePersistentSentryRegistry()
local g_isResolvingOverwatch = false
local g_hydratedPlayers = {}

local function persistLandSentries(playerID)
	if TacticalStateStore ~= nil and type(TacticalStateStore.SaveSection) == "function" then
		TacticalStateStore.SaveSection(playerID, "SL", g_persistentSentries.ExportEntries(playerID))
	end
end

local function persistAirOverwatch(playerID)
	if TacticalStateStore ~= nil and type(TacticalStateStore.SaveSection) == "function" then
		TacticalStateStore.SaveSection(playerID, "SA", g_airOverwatchRegistry.ExportEntries(playerID))
	end
end

local function persistOrbitalOverwatch(playerID)
	if TacticalStateStore ~= nil and type(TacticalStateStore.SaveSection) == "function" then
		TacticalStateStore.SaveSection(playerID, "SO", g_orbitalOverwatchRegistry.ExportEntries(playerID))
	end
end

local function isOrbitalUnit(unit)
	if type(unit.IsOrbitalUnit) == "function" and unit:IsOrbitalUnit() then
		return true
	end
	if type(unit.IsInOrbit) == "function" and unit:IsInOrbit() then
		return true
	end
	return false
end

local function isUnitInOrbit(unit)
	return unit ~= nil and type(unit.IsInOrbit) == "function" and unit:IsInOrbit() == true
end

local function isAttackingOrbitalUnit(unit)
	return unit ~= nil
		and isOrbitalUnit(unit)
		and isUnitInOrbit(unit)
		and type(unit.IsRanged) == "function"
		and unit:IsRanged() == true
end

local function isAirUnit(unit)
	return DomainTypes ~= nil and unit:GetDomainType() == DomainTypes.DOMAIN_AIR
end

local function isUnitAlive(unit)
	return unit ~= nil
		and not unit:IsDead()
		and not unit:IsDelayedDeath()
		and unit:GetCurrHitPoints() > 0
end

local function getTransportUnitID(unit)
	if unit == nil then
		return -1
	end
	if type(unit.IsCargo) == "function" and unit:IsCargo() and type(unit.GetTransportUnit) == "function" then
		local transport = unit:GetTransportUnit()
		if transport ~= nil then
			return transport:GetID()
		end
	end
	return -1
end

local function readMovingTargetSnapshot(unit)
	return {
		isDead = unit:IsDead(),
		isDelayedDeath = unit:IsDelayedDeath(),
		currentHP = unit:GetCurrHitPoints(),
		isOrbital = isOrbitalUnit(unit),
		isInOrbit = false,
		isAir = isAirUnit(unit)
	}
end

local function putOverwatchUnitToSleep(unit)
	if unit == nil or not isUnitAlive(unit) or (unit:GetMoves() or 0) <= 0 then
		return
	end
	if ActivityTypes ~= nil and unit:GetActivityType() ~= ActivityTypes.ACTIVITY_AWAKE then
		return
	end
	if MissionTypes ~= nil and MissionTypes.MISSION_SLEEP ~= nil then
		pcall(function() unit:PushMission(MissionTypes.MISSION_SLEEP) end)
	end
	if (unit:GetMoves() or 0) > 0
		and ActivityTypes ~= nil and unit:GetActivityType() == ActivityTypes.ACTIVITY_AWAKE
		and MissionTypes ~= nil and MissionTypes.MISSION_SKIP ~= nil then
		pcall(function() unit:PushMission(MissionTypes.MISSION_SKIP) end)
	end
end

local function buildAirSafetyCheck(airUnit, targetUnit, plot)
	local expectedCounter = 0
	if type(targetUnit.GetAirStrikeDefenseDamage) == "function" then
		local ok, val = pcall(function() return targetUnit:GetAirStrikeDefenseDamage(airUnit, false) end)
		if ok and type(val) == "number" then
			expectedCounter = val
		end
	end

	local interceptors = 0
	if type(airUnit.GetInterceptorCount) == "function" then
		local ok, val = pcall(function() return airUnit:GetInterceptorCount(plot, targetUnit, false, true) end)
		if ok and type(val) == "number" then
			interceptors = val
		end
	end

	return {
		currentHP = airUnit:GetCurrHitPoints(),
		expectedCounterDamage = expectedCounter,
		visibleInterceptors = interceptors,
		minRemainingHP = AIR_MIN_REMAINING_HP,
		varianceMultiplier = AIR_VARIANCE_MULTIPLIER,
		allowInterceptors = AIR_ALLOW_INTERCEPTORS
	}
end

local function readDefenderSnapshot(ownerID, movingPlayerID, defender, plotX, plotY, isVisible)
	local ux, uy = defender:GetX(), defender:GetY()
	local isRegisteredAtPos = g_persistentSentries.IsRegisteredAt(ownerID, defender:GetID(), ux, uy)
	local isSentry = SentryOverwatchCore.IsEffectiveLandSentry(
		defender:GetActivityType(),
		ActivityTypes.ACTIVITY_SENTRY,
		ActivityTypes.ACTIVITY_AWAKE,
		isRegisteredAtPos
	)
	local canStrike = isSentry and isVisible and defender:CanRangeStrikeAt(plotX, plotY, false, true)

	return {
		ownerID = ownerID,
		unitID = defender:GetID(),
		movingPlayerID = movingPlayerID,
		isSentry = isSentry,
		isDead = defender:IsDead(),
		isDelayedDeath = defender:IsDelayedDeath(),
		isEmbarked = defender:IsEmbarked(),
		isOrbital = isOrbitalUnit(defender),
		isAir = isAirUnit(defender),
		isOutOfAttacks = defender:IsOutOfAttacks(),
		canRangeStrikeAt = canStrike,
		isTargetVisible = isVisible
	}
end

local function readAirDefenderSnapshot(ownerID, movingPlayerID, airUnit, targetUnit, plot, plotX, plotY, isVisible)
	local ux, uy = airUnit:GetX(), airUnit:GetY()
	local isRegistered = g_airOverwatchRegistry.IsRegisteredAt(ownerID, airUnit:GetID(), ux, uy)
	local canStrike = isRegistered and isVisible and airUnit:CanRangeStrikeAt(plotX, plotY, false, true)
	local safetyCheck = nil
	if canStrike then
		safetyCheck = buildAirSafetyCheck(airUnit, targetUnit, plot)
	end

	return {
		ownerID = ownerID,
		unitID = airUnit:GetID(),
		movingPlayerID = movingPlayerID,
		x = ux,
		y = uy,
		isAir = isAirUnit(airUnit),
		isDead = airUnit:IsDead(),
		isDelayedDeath = airUnit:IsDelayedDeath(),
		isEmbarked = airUnit:IsEmbarked(),
		isOrbital = isOrbitalUnit(airUnit),
		isOutOfAttacks = airUnit:IsOutOfAttacks(),
		canRangeStrikeAt = canStrike,
		isTargetVisible = isVisible,
		safetyCheck = safetyCheck
	}
end

local function readOrbitalDefenderSnapshot(ownerID, movingPlayerID, orbitalUnit, plotX, plotY, isVisible)
	local ux, uy = orbitalUnit:GetX(), orbitalUnit:GetY()
	local isRegistered = g_orbitalOverwatchRegistry.IsRegisteredAt(ownerID, orbitalUnit:GetID(), ux, uy)
	local canStrike = isRegistered and isVisible and orbitalUnit:CanRangeStrikeAt(plotX, plotY, false, true)

	return {
		ownerID = ownerID,
		unitID = orbitalUnit:GetID(),
		movingPlayerID = movingPlayerID,
		x = ux,
		y = uy,
		isOrbital = isOrbitalUnit(orbitalUnit),
		isInOrbit = isUnitInOrbit(orbitalUnit),
		isRanged = (type(orbitalUnit.IsRanged) == "function" and orbitalUnit:IsRanged() == true),
		isDead = orbitalUnit:IsDead(),
		isDelayedDeath = orbitalUnit:IsDelayedDeath(),
		isOutOfAttacks = orbitalUnit:IsOutOfAttacks(),
		canRangeStrikeAt = canStrike,
		isTargetVisible = isVisible
	}
end

local function showOverwatchPopup(plot, plotX, plotY, appliedDamage)
	if Game == nil then
		return
	end
	if type(HexToWorld) ~= "function" or type(ToHexFromGrid) ~= "function" or type(Vector2) ~= "function" then
		return
	end
	if not plot:IsVisible(Game.GetActiveTeam()) then
		return
	end

	local worldPos = HexToWorld(ToHexFromGrid(Vector2(plotX, plotY)))
	local label = "[COLOR_RED]-" .. tostring(appliedDamage) .. " HP (Overwatch)[ENDCOLOR]"
	if type(AddPopupText) == "function" then
		pcall(AddPopupText, worldPos, label, 0)
	elseif Events ~= nil and Events.AddPopupTextEvent ~= nil then
		pcall(Events.AddPopupTextEvent, worldPos, label, 0)
	end
end

local function executeOverwatchShot(ownerID, defender, targetUnit, plot, plotX, plotY, phaseLabel)
	local damageBefore = targetUnit:GetDamage()
	local hpBefore = targetUnit:GetCurrHitPoints()

	local ok, err = pcall(function()
		defender:RangeStrike(plotX, plotY)
	end)
	if not ok then
		print("[SentryOverwatch] RangeStrike error: " .. tostring(err))
	end

	local primaryWorked = targetUnit:IsDead()
		or targetUnit:IsDelayedDeath()
		or targetUnit:GetDamage() > damageBefore
		or defender:IsOutOfAttacks()

	if primaryWorked then
		local dealt = math.max(0, targetUnit:GetDamage() - damageBefore)
		g_turnTracker.MarkFired(ownerID, defender:GetID())
		print(string.format(
			"[SentryOverwatch] %s PRIMARY RangeStrike: player=%d unit=%d -> target=%s at (%d,%d) dmg=%d",
			phaseLabel, ownerID, defender:GetID(), tostring(targetUnit:GetName()), plotX, plotY, dealt
		))
		return true
	end

	local rawDamage = defender:GetRangeCombatDamageVsUnit(targetUnit, true)
	local outcome = SentryOverwatchCore.ComputeFallbackOutcome(rawDamage, hpBefore)
	if outcome.appliedDamage <= 0 then
		return false
	end

	targetUnit:ChangeDamage(outcome.appliedDamage, ownerID)
	defender:ChangeExperience(FALLBACK_RANGED_XP)
	defender:SetMadeAttack(true)
	defender:SetMoves(0)
	g_turnTracker.MarkFired(ownerID, defender:GetID())
	showOverwatchPopup(plot, plotX, plotY, outcome.appliedDamage)

	print(string.format(
		"[SentryOverwatch] %s FALLBACK ChangeDamage: player=%d unit=%d -> target=%s at (%d,%d) dmg=%d",
		phaseLabel, ownerID, defender:GetID(), tostring(targetUnit:GetName()), plotX, plotY, outcome.appliedDamage
	))
	return true
end

local function executeAirOverwatchShot(ownerID, airUnit, targetUnit, plot, plotX, plotY, phaseLabel)
	local targetDmgBefore = targetUnit:GetDamage()
	local targetHPBefore = targetUnit:GetCurrHitPoints()
	local airDmgBefore = airUnit:GetDamage()
	local airHPBefore = airUnit:GetCurrHitPoints()

	if MissionTypes ~= nil and MissionTypes.MISSION_MOVE_TO ~= nil then
		local ok, err = pcall(function()
			airUnit:PushMission(MissionTypes.MISSION_MOVE_TO, plotX, plotY)
		end)
		if not ok then
			print("[SentryOverwatch] Air PushMission error: " .. tostring(err))
		end
	end

	local primaryWorked = targetUnit:IsDead()
		or targetUnit:IsDelayedDeath()
		or targetUnit:GetDamage() > targetDmgBefore
		or airUnit:GetDamage() > airDmgBefore
		or airUnit:IsOutOfAttacks()

	if primaryWorked then
		local dealt = math.max(0, targetUnit:GetDamage() - targetDmgBefore)
		local taken = math.max(0, airUnit:GetDamage() - airDmgBefore)
		g_turnTracker.MarkFired(ownerID, airUnit:GetID())
		print(string.format(
			"[SentryOverwatch] %s PRIMARY AirStrike: player=%d unit=%d -> target=%s at (%d,%d) dmg=%d selfDmg=%d",
			phaseLabel, ownerID, airUnit:GetID(), tostring(targetUnit:GetName()), plotX, plotY, dealt, taken
		))
		return true
	end

	local rawTargetDmg = airUnit:GetAirCombatDamage(targetUnit, true, nil)
	local targetOutcome = SentryOverwatchCore.ComputeFallbackOutcome(rawTargetDmg, targetHPBefore)
	if targetOutcome.appliedDamage <= 0 then
		return false
	end

	local rawSelfDmg = targetUnit:GetAirStrikeDefenseDamage(airUnit, true)
	local selfOutcome = SentryOverwatchCore.ComputeFallbackOutcome(rawSelfDmg, airHPBefore)

	targetUnit:ChangeDamage(targetOutcome.appliedDamage, ownerID)
	if selfOutcome.appliedDamage > 0 then
		airUnit:ChangeDamage(selfOutcome.appliedDamage, targetUnit:GetOwner())
	end
	airUnit:ChangeExperience(FALLBACK_RANGED_XP)
	airUnit:SetMadeAttack(true)
	airUnit:SetMoves(0)
	g_turnTracker.MarkFired(ownerID, airUnit:GetID())
	showOverwatchPopup(plot, plotX, plotY, targetOutcome.appliedDamage)

	print(string.format(
		"[SentryOverwatch] %s FALLBACK AirStrike: player=%d unit=%d -> target=%s at (%d,%d) dmg=%d selfDmg=%d",
		phaseLabel, ownerID, airUnit:GetID(), tostring(targetUnit:GetName()), plotX, plotY, targetOutcome.appliedDamage, selfOutcome.appliedDamage
	))
	return true
end

local function processOverwatchForOwner(ownerID, movingPlayerID, movingTeamID, movingIsAlien, movingUnit, plot, plotX, plotY)
	local ownerPlayer = Players[ownerID]
	if ownerPlayer == nil or not ownerPlayer:IsAlive() or ownerPlayer:IsAlien() then
		return
	end

	local ownerTeamID = ownerPlayer:GetTeam()
	local ownerTeam = Teams[ownerTeamID]
	local isAtWar = (ownerTeam ~= nil and ownerTeam:IsAtWar(movingTeamID))
	local hostile = SentryOverwatchCore.IsHostileTarget({
		ownerID = ownerID,
		movingPlayerID = movingPlayerID,
		isAtWar = isAtWar,
		movingIsAlien = movingIsAlien
	})
	if not hostile or not plot:IsVisible(ownerTeamID) then
		return
	end

	for defender in ownerPlayer:Units() do
		if not isUnitAlive(movingUnit) then
			return
		end

		if isAirUnit(defender) then
			local airSnap = readAirDefenderSnapshot(ownerID, movingPlayerID, defender, movingUnit, plot, plotX, plotY, true)
			if SentryOverwatchCore.IsEligibleAirDefender(airSnap, g_turnTracker, g_airOverwatchRegistry) then
				executeAirOverwatchShot(ownerID, defender, movingUnit, plot, plotX, plotY, "AIR-OVERWATCH")
			end
		elseif isAttackingOrbitalUnit(defender) then
			local orbitalSnap = readOrbitalDefenderSnapshot(ownerID, movingPlayerID, defender, plotX, plotY, true)
			if SentryOverwatchCore.IsEligibleOrbitalDefender(orbitalSnap, g_turnTracker, g_orbitalOverwatchRegistry) then
				executeOverwatchShot(ownerID, defender, movingUnit, plot, plotX, plotY, "ORBITAL-OVERWATCH")
			end
		else
			local snap = readDefenderSnapshot(ownerID, movingPlayerID, defender, plotX, plotY, true)
			if SentryOverwatchCore.IsEligibleDefender(snap, g_turnTracker) then
				local wasReg = g_persistentSentries.IsRegisteredAt(ownerID, defender:GetID(), defender:GetX(), defender:GetY())
				g_persistentSentries.Register(ownerID, defender:GetID(), defender:GetX(), defender:GetY())
				if not wasReg then persistLandSentries(ownerID) end
				executeOverwatchShot(ownerID, defender, movingUnit, plot, plotX, plotY, "OVERWATCH")
			end
		end
	end
end

local function updateRegistriesOnUnitMove(movingPlayerID, movingUnitID, movingUnit, plotX, plotY)
	if g_persistentSentries.IsRegistered(movingPlayerID, movingUnitID)
		and not g_persistentSentries.IsRegisteredAt(movingPlayerID, movingUnitID, plotX, plotY) then
		g_persistentSentries.Unregister(movingPlayerID, movingUnitID)
		persistLandSentries(movingPlayerID)
	end

	local airEntry = g_airOverwatchRegistry.GetEntry(movingPlayerID, movingUnitID)
	if airEntry ~= nil then
		local currentTransportID = getTransportUnitID(movingUnit)
		local decision = SentryOverwatchCore.ShouldKeepAirOverwatchAfterMove(airEntry, plotX, plotY, currentTransportID)
		if decision == "UPDATE_CARRIER_POS" then
			g_airOverwatchRegistry.UpdatePosition(movingPlayerID, movingUnitID, plotX, plotY)
			persistAirOverwatch(movingPlayerID)
		elseif decision == "CANCEL_REBASE" then
			g_airOverwatchRegistry.Unregister(movingPlayerID, movingUnitID)
			persistAirOverwatch(movingPlayerID)
		end
	end
end

local function handleUnitSetXY(movingPlayerID, movingUnitID, plotX, plotY)
	if plotX == nil or plotY == nil or plotX < 0 or plotY < 0 then
		return
	end

	local movingPlayer = Players[movingPlayerID]
	if movingPlayer == nil then
		return
	end

	local movingUnit = movingPlayer:GetUnitByID(movingUnitID)
	updateRegistriesOnUnitMove(movingPlayerID, movingUnitID, movingUnit, plotX, plotY)

	local plot = Map.GetPlot(plotX, plotY)
	if movingUnit == nil or plot == nil then
		return
	end

	if not SentryOverwatchCore.IsEligibleMovingTarget(readMovingTargetSnapshot(movingUnit)) then
		return
	end

	local movingTeamID = movingUnit:GetTeam()
	local movingIsAlien = movingPlayer:IsAlien()
	local maxMajorCivs = (GameDefines ~= nil and GameDefines.MAX_MAJOR_CIVS) or 8

	for ownerID = 0, maxMajorCivs - 1 do
		if not isUnitAlive(movingUnit) then
			return
		end
		processOverwatchForOwner(ownerID, movingPlayerID, movingTeamID, movingIsAlien, movingUnit, plot, plotX, plotY)
	end
end

local function ensureHydrated(playerID)
	if playerID == nil or g_hydratedPlayers[playerID] then
		return
	end
	if Players == nil or Players[playerID] == nil then
		return
	end
	local player = Players[playerID]
	if player:IsAlien() then
		g_hydratedPlayers[playerID] = true
		return
	end
	g_hydratedPlayers[playerID] = true

	if TacticalStateStore == nil or type(TacticalStateStore.LoadSection) ~= "function" then
		return
	end

	local restoredLand, restoredAir, restoredOrbital = 0, 0, 0
	local droppedLand, droppedAir, droppedOrbital = 0, 0, 0

	local savedSL = TacticalStateStore.LoadSection(playerID, "SL")
	if type(savedSL) == "table" and next(savedSL) ~= nil then
		local validSL = {}
		for uid, entry in pairs(savedSL) do
			local u = (type(player.GetUnitByID) == "function") and player:GetUnitByID(uid) or nil
			if u ~= nil and isUnitAlive(u) and not isAirUnit(u) and not isOrbitalUnit(u) then
				validSL[uid] = { x = u:GetX(), y = u:GetY(), transportID = -1 }
				restoredLand = restoredLand + 1
			else
				droppedLand = droppedLand + 1
			end
		end
		g_persistentSentries.ImportEntries(playerID, validSL)
		if droppedLand > 0 then persistLandSentries(playerID) end
	end

	local savedSA = TacticalStateStore.LoadSection(playerID, "SA")
	if type(savedSA) == "table" and next(savedSA) ~= nil then
		local validSA = {}
		for uid, entry in pairs(savedSA) do
			local u = (type(player.GetUnitByID) == "function") and player:GetUnitByID(uid) or nil
			if u ~= nil and isUnitAlive(u) and isAirUnit(u) then
				validSA[uid] = { x = u:GetX(), y = u:GetY(), transportID = getTransportUnitID(u) }
				restoredAir = restoredAir + 1
			else
				droppedAir = droppedAir + 1
			end
		end
		g_airOverwatchRegistry.ImportEntries(playerID, validSA)
		if droppedAir > 0 then persistAirOverwatch(playerID) end
	end

	local savedSO = TacticalStateStore.LoadSection(playerID, "SO")
	if type(savedSO) == "table" and next(savedSO) ~= nil then
		local validSO = {}
		for uid, entry in pairs(savedSO) do
			local u = (type(player.GetUnitByID) == "function") and player:GetUnitByID(uid) or nil
			if u ~= nil and isUnitAlive(u) and isAttackingOrbitalUnit(u) then
				validSO[uid] = { x = u:GetX(), y = u:GetY(), transportID = -1 }
				restoredOrbital = restoredOrbital + 1
			else
				droppedOrbital = droppedOrbital + 1
			end
		end
		g_orbitalOverwatchRegistry.ImportEntries(playerID, validSO)
		if droppedOrbital > 0 then persistOrbitalOverwatch(playerID) end
	end

	local totalRestored = restoredLand + restoredAir + restoredOrbital
	if totalRestored > 0 then
		print(string.format("[SentryOverwatch] Restored player=%d sentries: land=%d air=%d orbital=%d",
			playerID, restoredLand, restoredAir, restoredOrbital))
		if Events ~= nil and Events.SerialEventUnitInfoDirty ~= nil and type(Events.SerialEventUnitInfoDirty.Fire) == "function" then
			pcall(function() Events.SerialEventUnitInfoDirty.Fire() end)
		end
	end
end

local function restorePersistentUnitsForPlayer(playerID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil or not player:IsAlive() or player:IsAlien() or MissionTypes == nil then
		return
	end

	local landChanged, airChanged, orbitalChanged = false, false, false
	for unit in player:Units() do
		local unitID = unit:GetID()
		local ux, uy = unit:GetX(), unit:GetY()

		-- Capture any existing Alert sentries (e.g. immediately after loading a save).
		if not isAirUnit(unit) and isUnitAlive(unit) and unit:GetActivityType() == ActivityTypes.ACTIVITY_SENTRY then
			if not g_persistentSentries.IsRegisteredAt(playerID, unitID, ux, uy) then
				landChanged = true
			end
			g_persistentSentries.Register(playerID, unitID, ux, uy)
		end

		if g_persistentSentries.IsRegistered(playerID, unitID) then
			if not isUnitAlive(unit) or not g_persistentSentries.IsRegisteredAt(playerID, unitID, ux, uy) then
				g_persistentSentries.Unregister(playerID, unitID)
				landChanged = true
			elseif unit:GetActivityType() == ActivityTypes.ACTIVITY_AWAKE and unit:GetMoves() > 0 and MissionTypes.MISSION_ALERT ~= nil then
				pcall(function() unit:PushMission(MissionTypes.MISSION_ALERT) end)
			end
		end

		if g_airOverwatchRegistry.IsRegistered(playerID, unitID) then
			if not isUnitAlive(unit) or not isAirUnit(unit) or not g_airOverwatchRegistry.IsRegisteredAt(playerID, unitID, ux, uy) then
				g_airOverwatchRegistry.Unregister(playerID, unitID)
				airChanged = true
			else
				putOverwatchUnitToSleep(unit)
			end
		end

		if g_orbitalOverwatchRegistry.IsRegistered(playerID, unitID) then
			if not isUnitAlive(unit) or not isAttackingOrbitalUnit(unit) or not g_orbitalOverwatchRegistry.IsRegisteredAt(playerID, unitID, ux, uy) then
				g_orbitalOverwatchRegistry.Unregister(playerID, unitID)
				orbitalChanged = true
			else
				putOverwatchUnitToSleep(unit)
			end
		end
	end

	if landChanged then persistLandSentries(playerID) end
	if airChanged then persistAirOverwatch(playerID) end
	if orbitalChanged then persistOrbitalOverwatch(playerID) end
end

local function collectPlotTargetsForDefender(ownerID, ownerTeamID, ownerTeam, defender, plot, dist, isAir, candidates)
	local numUnits = plot:GetNumUnits()
	local px, py = plot:GetX(), plot:GetY()

	for i = 0, numUnits - 1 do
		local candidateUnit = plot:GetUnit(i)
		if candidateUnit ~= nil and SentryOverwatchCore.IsEligibleMovingTarget(readMovingTargetSnapshot(candidateUnit)) then
			local cOwnerID = candidateUnit:GetOwner()
			local cOwner = Players[cOwnerID]
			local hostile = SentryOverwatchCore.IsHostileTarget({
				ownerID = ownerID,
				movingPlayerID = cOwnerID,
				isAtWar = (ownerTeam ~= nil and ownerTeam:IsAtWar(candidateUnit:GetTeam())),
				movingIsAlien = (cOwner ~= nil and cOwner:IsAlien())
			})
			local safe = (not isAir) or SentryOverwatchCore.IsSafeAirStrike(buildAirSafetyCheck(defender, candidateUnit, plot))
			if hostile and safe then
				table.insert(candidates, {
					unitID = candidateUnit:GetID(),
					unit = candidateUnit,
					plot = plot,
					plotX = px,
					plotY = py,
					currentHP = candidateUnit:GetCurrHitPoints(),
					distance = dist
				})
			end
		end
	end
end

local function collectTargetsInRange(ownerID, ownerTeamID, ownerTeam, defender, isAir, minDistance)
	local range = defender:Range()
	if range == nil or range <= 0 then
		return {}
	end

	local minDist = minDistance or 1
	local ux, uy = defender:GetX(), defender:GetY()
	local candidates = {}

	for dx = -range, range do
		for dy = -range, range do
			local plot = Map.GetPlotXY(ux, uy, dx, dy)
			if plot ~= nil and plot:IsVisible(ownerTeamID) then
				local px, py = plot:GetX(), plot:GetY()
				local dist = Map.PlotDistance(ux, uy, px, py)
				if dist >= minDist and dist <= range and defender:CanRangeStrikeAt(px, py, false, true) then
					collectPlotTargetsForDefender(ownerID, ownerTeamID, ownerTeam, defender, plot, dist, isAir, candidates)
				end
			end
		end
	end

	return candidates
end

local function handleAirUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
	local unitID = unit:GetID()
	if not g_airOverwatchRegistry.IsRegistered(ownerID, unitID) then
		return
	end
	if not isUnitAlive(unit)
		or unit:GetActivityType() == ActivityTypes.ACTIVITY_INTERCEPT
		or not g_airOverwatchRegistry.IsRegisteredAt(ownerID, unitID, unit:GetX(), unit:GetY()) then
		g_airOverwatchRegistry.Unregister(ownerID, unitID)
		return
	end
	if unit:IsOutOfAttacks() or g_turnTracker.HasFired(ownerID, unitID) then
		return
	end

	local candidates = collectTargetsInRange(ownerID, ownerTeamID, ownerTeam, unit, true, 1)
	local best = SentryOverwatchCore.SelectBestTarget(candidates)
	if best ~= nil then
		executeAirOverwatchShot(ownerID, unit, best.unit, best.plot, best.plotX, best.plotY, "AIR-TURN-END")
	end
end

local function handleOrbitalUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
	local unitID = unit:GetID()
	if not g_orbitalOverwatchRegistry.IsRegistered(ownerID, unitID) then
		return
	end
	if not isUnitAlive(unit)
		or not isAttackingOrbitalUnit(unit)
		or not g_orbitalOverwatchRegistry.IsRegisteredAt(ownerID, unitID, unit:GetX(), unit:GetY()) then
		g_orbitalOverwatchRegistry.Unregister(ownerID, unitID)
		return
	end
	if unit:IsOutOfAttacks() or g_turnTracker.HasFired(ownerID, unitID) then
		return
	end

	local candidates = collectTargetsInRange(ownerID, ownerTeamID, ownerTeam, unit, false, 0)
	local best = SentryOverwatchCore.SelectBestTarget(candidates)
	if best ~= nil then
		executeOverwatchShot(ownerID, unit, best.unit, best.plot, best.plotX, best.plotY, "ORBITAL-TURN-END")
	end
end

local function handleLandUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
	local unitID = unit:GetID()
	if not isUnitAlive(unit) then
		g_persistentSentries.Unregister(ownerID, unitID)
		return
	end

	local ux, uy = unit:GetX(), unit:GetY()
	local activity = unit:GetActivityType()
	local isRegisteredAtPos = g_persistentSentries.IsRegisteredAt(ownerID, unitID, ux, uy)
	local isActiveSentry = (activity == ActivityTypes.ACTIVITY_SENTRY)
	local keepRegistered = isActiveSentry or (isRegisteredAtPos and SentryOverwatchCore.ShouldKeepLandSentryAtTurnEnd(
		activity,
		ActivityTypes.ACTIVITY_SENTRY,
		ActivityTypes.ACTIVITY_AWAKE,
		unit:IsOutOfAttacks(),
		g_turnTracker.HasFired(ownerID, unitID)
	))

	if not keepRegistered then
		g_persistentSentries.Unregister(ownerID, unitID)
		return
	end

	g_persistentSentries.Register(ownerID, unitID, ux, uy)
	if not unit:IsEmbarked() and not isOrbitalUnit(unit) and not unit:IsOutOfAttacks() and not g_turnTracker.HasFired(ownerID, unitID) then
		local best = SentryOverwatchCore.SelectBestTarget(collectTargetsInRange(ownerID, ownerTeamID, ownerTeam, unit, false))
		if best ~= nil then
			executeOverwatchShot(ownerID, unit, best.unit, best.plot, best.plotX, best.plotY, "TURN-END")
		elseif activity == ActivityTypes.ACTIVITY_AWAKE and unit:GetMoves() > 0 and MissionTypes ~= nil and MissionTypes.MISSION_ALERT ~= nil then
			pcall(function() unit:PushMission(MissionTypes.MISSION_ALERT) end)
		end
	end
end

local function handleActivePlayerTurnEnd()
	if Game == nil then
		return
	end
	local ownerID = Game.GetActivePlayer()
	ensureHydrated(ownerID)
	local ownerPlayer = Players[ownerID]
	if ownerPlayer == nil or not ownerPlayer:IsAlive() or ownerPlayer:IsAlien() then
		return
	end

	local ownerTeamID = ownerPlayer:GetTeam()
	local ownerTeam = Teams[ownerTeamID]

	for unit in ownerPlayer:Units() do
		if isAirUnit(unit) then
			handleAirUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
		elseif isOrbitalUnit(unit) and isUnitInOrbit(unit) then
			handleOrbitalUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
		else
			handleLandUnitTurnEnd(ownerID, ownerTeamID, ownerTeam, unit)
		end
	end
	persistLandSentries(ownerID)
	persistAirOverwatch(ownerID)
	persistOrbitalOverwatch(ownerID)
end

local function OnToggleAirUnit(playerID, unitID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil then
		return
	end
	local unit = player:GetUnitByID(unitID)
	if unit == nil or not isUnitAlive(unit) or not isAirUnit(unit) then
		g_airOverwatchRegistry.Unregister(playerID, unitID)
		persistAirOverwatch(playerID)
		return
	end

	local ux, uy = unit:GetX(), unit:GetY()
	local transportID = getTransportUnitID(unit)
	local nowEnabled = false
	if g_airOverwatchRegistry.IsRegisteredAt(playerID, unitID, ux, uy) then
		g_airOverwatchRegistry.Unregister(playerID, unitID)
		nowEnabled = false
	else
		g_airOverwatchRegistry.Register(playerID, unitID, ux, uy, transportID)
		nowEnabled = true
		putOverwatchUnitToSleep(unit)
	end
	persistAirOverwatch(playerID)

	if LuaEvents ~= nil and LuaEvents.SentryOverwatch_AirStateChanged ~= nil then
		LuaEvents.SentryOverwatch_AirStateChanged(playerID, unitID, nowEnabled)
	end
	print(string.format("[SentryOverwatch] Air Overwatch %s for player=%d unit=%d at (%d,%d) transport=%d",
		nowEnabled and "ENABLED" or "DISABLED", playerID, unitID, ux, uy, transportID))
end

local function OnQueryAirUnit(playerID, unitID, outBox)
	if outBox == nil then
		return
	end
	ensureHydrated(playerID)
	local player = Players[playerID]
	local unit = (player ~= nil) and player:GetUnitByID(unitID) or nil
	if unit == nil or not isUnitAlive(unit) or not isAirUnit(unit) then
		outBox.enabled = false
		return
	end
	outBox.enabled = g_airOverwatchRegistry.IsRegisteredAt(playerID, unitID, unit:GetX(), unit:GetY())
end

local function OnToggleOrbitalUnit(playerID, unitID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil then
		return
	end
	local unit = player:GetUnitByID(unitID)
	if unit == nil or not isUnitAlive(unit) or not isAttackingOrbitalUnit(unit) then
		g_orbitalOverwatchRegistry.Unregister(playerID, unitID)
		persistOrbitalOverwatch(playerID)
		return
	end

	local ux, uy = unit:GetX(), unit:GetY()
	local nowEnabled = false
	if g_orbitalOverwatchRegistry.IsRegisteredAt(playerID, unitID, ux, uy) then
		g_orbitalOverwatchRegistry.Unregister(playerID, unitID)
		nowEnabled = false
	else
		g_orbitalOverwatchRegistry.Register(playerID, unitID, ux, uy)
		nowEnabled = true
		putOverwatchUnitToSleep(unit)
	end
	persistOrbitalOverwatch(playerID)

	print(string.format("[SentryOverwatch] Orbital Overwatch %s for player=%d unit=%d at (%d,%d)",
		nowEnabled and "ENABLED" or "DISABLED", playerID, unitID, ux, uy))
end

local function OnQueryOrbitalUnit(playerID, unitID, outBox)
	if outBox == nil then
		return
	end
	ensureHydrated(playerID)
	local player = Players[playerID]
	local unit = (player ~= nil) and player:GetUnitByID(unitID) or nil
	if unit == nil or not isUnitAlive(unit) or not isAttackingOrbitalUnit(unit) then
		outBox.enabled = false
		return
	end
	outBox.enabled = g_orbitalOverwatchRegistry.IsRegisteredAt(playerID, unitID, unit:GetX(), unit:GetY())
end

local function OnLoadScreenClose()
	if Game ~= nil then
		ensureHydrated(Game.GetActivePlayer())
	end
end

local function OnUnitSetXY(movingPlayerID, movingUnitID, plotX, plotY)
	if g_isResolvingOverwatch then
		return
	end

	g_isResolvingOverwatch = true
	local ok, err = pcall(handleUnitSetXY, movingPlayerID, movingUnitID, plotX, plotY)
	g_isResolvingOverwatch = false

	if not ok then
		print("[SentryOverwatch] Error in OnUnitSetXY: " .. tostring(err))
	end
end

local function OnPlayerDoTurn(playerID)
	g_turnTracker.ResetPlayer(playerID)
	restorePersistentUnitsForPlayer(playerID)
end

local function OnActivePlayerTurnStart()
	if Game == nil then
		return
	end
	local ok, err = pcall(restorePersistentUnitsForPlayer, Game.GetActivePlayer())
	if not ok then
		print("[SentryOverwatch] Error in OnActivePlayerTurnStart: " .. tostring(err))
	end
end

local function OnActivePlayerTurnEnd()
	if g_isResolvingOverwatch then
		return
	end

	g_isResolvingOverwatch = true
	local ok, err = pcall(handleActivePlayerTurnEnd)
	g_isResolvingOverwatch = false

	if not ok then
		print("[SentryOverwatch] Error in OnActivePlayerTurnEnd: " .. tostring(err))
	end
end

GameEvents.UnitSetXY.Add(OnUnitSetXY)
GameEvents.PlayerDoTurn.Add(OnPlayerDoTurn)
if Events ~= nil and Events.ActivePlayerTurnStart ~= nil then
	Events.ActivePlayerTurnStart.Add(OnActivePlayerTurnStart)
end
if Events ~= nil and Events.ActivePlayerTurnEnd ~= nil then
	Events.ActivePlayerTurnEnd.Add(OnActivePlayerTurnEnd)
end
if Events ~= nil and Events.LoadScreenClose ~= nil then
	Events.LoadScreenClose.Add(OnLoadScreenClose)
end
if LuaEvents ~= nil then
	if LuaEvents.SentryOverwatch_ToggleAirUnit ~= nil then
		LuaEvents.SentryOverwatch_ToggleAirUnit.Add(OnToggleAirUnit)
	end
	if LuaEvents.SentryOverwatch_QueryAirUnit ~= nil then
		LuaEvents.SentryOverwatch_QueryAirUnit.Add(OnQueryAirUnit)
	end
	if LuaEvents.SentryOverwatch_ToggleOrbitalUnit ~= nil then
		LuaEvents.SentryOverwatch_ToggleOrbitalUnit.Add(OnToggleOrbitalUnit)
	end
	if LuaEvents.SentryOverwatch_QueryOrbitalUnit ~= nil then
		LuaEvents.SentryOverwatch_QueryOrbitalUnit.Add(OnQueryOrbitalUnit)
	end
end
if Game ~= nil and Players ~= nil then
	pcall(function() ensureHydrated(Game.GetActivePlayer()) end)
end
print("[SentryOverwatch] Loaded and registered (Land/Naval + Air + Orbital Overwatch Model A + Persistence).")
