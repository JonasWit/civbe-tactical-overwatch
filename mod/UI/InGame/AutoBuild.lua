-------------------------------------------------------------------------------
-- AutoBuild.lua
--
-- Purpose:
--   Thin CivBE engine adapter for per-city Auto-Build Buildings.
--   Automatically queues Advisor-recommended normal buildings first, then
--   falls back to the cheapest constructible normal building. Replaces IDLE
--   and City Process (Energy/Science/etc.) orders immediately when a normal
--   building is available, lets in-progress Units/Wonders/Buildings finish
--   first, cancels immediately on manual player override, and persists
--   enabled cities across Save/Load via TacticalStateStore.
--
-- Inputs:
--   CivBE globals: GameEvents, Events, LuaEvents, Players, Game, GameInfo,
--   OrderTypes, AdvisorTypes.
--
-- Guarantees:
--   - Single listener registration per Lua context.
--   - Handles CivBE callable-table GameInfo.Buildings safely.
--   - Re-entrancy and async CityPushOrder guarded so replacing a Process
--     never self-cancels on the immediate CityView refresh.
--   - Calls Game.SetAdvisorRecommenderCity(city) before querying advisors.
--   - Never queues World Wonders, National Wonders, Units, or Projects.
-------------------------------------------------------------------------------

if AutoBuildCore == nil and type(include) == "function" then
	include("AutoBuildCore")
end
if TacticalStateStore == nil and type(include) == "function" then
	pcall(include, "TacticalStateStore")
end

if g_AutoBuildRegistered then
	return
end
g_AutoBuildRegistered = true

local g_registry = AutoBuildCore.CreateCityRegistry()
local g_isAssigningOrder = false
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

local function isCityEligible(city)
	if city == nil then
		return false
	end
	if type(city.IsPuppet) == "function" and city:IsPuppet() then
		return false
	end
	if type(city.IsRazing) == "function" and city:IsRazing() then
		return false
	end
	if type(city.IsResistance) == "function" and city:IsResistance() then
		return false
	end
	if type(city.IsOutpost) == "function" and city:IsOutpost() then
		return false
	end
	return true
end

local function persistPlayerState(playerID)
	if TacticalStateStore == nil or type(TacticalStateStore.SaveSection) ~= "function" then
		return
	end
	TacticalStateStore.SaveSection(playerID, "AB", g_registry.ExportEntries(playerID))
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
	local saved = TacticalStateStore.LoadSection(playerID, "AB")
	if type(saved) ~= "table" or next(saved) == nil then
		return
	end

	local player = Players[playerID]
	local pruned = {}
	local restoredCount = 0
	local droppedCount = 0
	for cityID, entry in pairs(saved) do
		local city = (type(player.GetCityByID) == "function") and player:GetCityByID(cityID) or nil
		if city ~= nil and isCityEligible(city) then
			pruned[cityID] = entry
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
		print(string.format("[AutoBuild] Restored %d cities for player=%d (pruned=%d)", restoredCount, playerID, droppedCount))
	end
end

local function readCurrentProductionOrder(city)
	if city == nil then
		return { kind = "IDLE", id = -1 }
	end
	local qLen = (type(city.GetOrderQueueLength) == "function" and city:GetOrderQueueLength()) or 0
	local bID = (type(city.GetProductionBuilding) == "function" and city:GetProductionBuilding()) or -1
	local uID = (type(city.GetProductionUnit) == "function" and city:GetProductionUnit()) or -1
	local pID = (type(city.GetProductionProject) == "function" and city:GetProductionProject()) or -1
	local prID = (type(city.GetProductionProcess) == "function" and city:GetProductionProcess()) or -1

	if bID ~= nil and bID >= 0 then
		return { kind = "BUILDING", id = bID }
	end
	if uID ~= nil and uID >= 0 then
		return { kind = "UNIT", id = uID }
	end
	if pID ~= nil and pID >= 0 then
		return { kind = "PROJECT", id = pID }
	end
	if prID ~= nil and prID >= 0 then
		return { kind = "PROCESS", id = prID }
	end
	if qLen <= 0 then
		return { kind = "IDLE", id = -1 }
	end
	return { kind = "IDLE", id = -1 }
end

local function syncManualOverrideForCity(playerID, city)
	if g_isAssigningOrder or city == nil then
		return false
	end
	local cityID = city:GetID()
	if not g_registry.IsEnabled(playerID, cityID) then
		return false
	end
	if not isCityEligible(city) then
		g_registry.SetEnabled(playerID, cityID, false)
		persistPlayerState(playerID)
		return true
	end

	local expected = g_registry.GetExpectedOrder(playerID, cityID)
	local replacing = g_registry.GetReplacingOrder(playerID, cityID)
	local current = readCurrentProductionOrder(city)

	-- Clear the async CityPushOrder grace window once the engine applies our order or becomes idle.
	if replacing ~= nil and (current.kind == "IDLE"
		or (expected ~= nil and current.kind == expected.kind and (current.id or -1) == (expected.id or -1))) then
		g_registry.ClearReplacingOrder(playerID, cityID)
		replacing = nil
	end

	if AutoBuildCore.HasManualProductionOverride(expected, current, replacing) then
		g_registry.SetEnabled(playerID, cityID, false)
		persistPlayerState(playerID)
		print(string.format("[AutoBuild] Cancelled by manual production choice: city=%s(id=%d) new=%s(%d)",
			tostring(city:GetName()), cityID, tostring(current.kind), current.id or -1))
		return true
	end
	return false
end

local function countBuildingAdvisorRecommendations(buildingID)
	if Game == nil or type(Game.IsBuildingRecommended) ~= "function" or AdvisorTypes == nil then
		return 0
	end
	local numAdvisors = AdvisorTypes.NUM_ADVISOR_TYPES or 5
	local count = 0
	for iAdvisor = 0, numAdvisors - 1 do
		local ok, rec = pcall(function() return Game.IsBuildingRecommended(buildingID, iAdvisor) end)
		if ok and rec == true then
			count = count + 1
		end
	end
	return count
end

local function collectBuildingCandidates(city)
	if GameInfo == nil or not isCallable(GameInfo.Buildings) or GameInfo.BuildingClasses == nil then
		return {}
	end
	if Game ~= nil and type(Game.SetAdvisorRecommenderCity) == "function" then
		pcall(function() Game.SetAdvisorRecommenderCity(city) end)
	end

	local candidates = {}
	local okIter, iterErr = pcall(function()
		for building in GameInfo.Buildings() do
			local bID = building.ID
			local classInfo = GameInfo.BuildingClasses[building.BuildingClass]
			local isNormal = AutoBuildCore.IsNormalBuildingClass(classInfo)
			if isNormal then
				local okCan, canConstruct = pcall(function() return city:CanConstruct(bID) end)
				if okCan and canConstruct == true then
					local cost = building.Cost or 999999
					if type(city.GetBuildingProductionNeeded) == "function" then
						local okCost, needed = pcall(function() return city:GetBuildingProductionNeeded(bID) end)
						if okCost and type(needed) == "number" and needed > 0 then
							cost = needed
						end
					end
					table.insert(candidates, {
						buildingID = bID,
						buildingType = building.Type,
						cost = cost,
						advisorCount = countBuildingAdvisorRecommendations(bID),
						canConstruct = true,
						isNormalBuilding = true
					})
				end
			end
		end
	end)
	if not okIter then
		print("[AutoBuild] Buildings iteration error: " .. tostring(iterErr))
	end
	return candidates
end

local function assignNextBuildingForCity(playerID, city, isInitialToggle)
	if city == nil or not isCityEligible(city) then
		return false
	end
	local cityID = city:GetID()
	local current = readCurrentProductionOrder(city)
	if not AutoBuildCore.CanAutoReplaceOrder(current) then
		if isInitialToggle then
			g_registry.ClearReplacingOrder(playerID, cityID)
			g_registry.SetExpectedOrder(playerID, cityID, current)
			persistPlayerState(playerID)
			print(string.format("[AutoBuild] City=%s(id=%d) keeping in-progress %s(%d); will auto-build when finished",
				tostring(city:GetName()), cityID, tostring(current.kind), current.id or -1))
		end
		return false
	end

	local candidates = collectBuildingCandidates(city)
	local chosen = AutoBuildCore.SelectNextBuilding(candidates)
	if chosen == nil then
		g_registry.ClearReplacingOrder(playerID, cityID)
		g_registry.SetExpectedOrder(playerID, cityID, current)
		persistPlayerState(playerID)
		if isInitialToggle then
			print(string.format("[AutoBuild] City=%s(id=%d) no constructible normal buildings available; waiting for new tech",
				tostring(city:GetName()), cityID))
		end
		return false
	end

	if Game ~= nil and type(Game.CityPushOrder) == "function" and OrderTypes ~= nil and OrderTypes.ORDER_CONSTRUCT ~= nil then
		if current.kind == "PROCESS" then
			g_registry.SetReplacingOrder(playerID, cityID, current)
		else
			g_registry.ClearReplacingOrder(playerID, cityID)
		end
		g_registry.SetExpectedOrder(playerID, cityID, { kind = "BUILDING", id = chosen.buildingID })

		g_isAssigningOrder = true
		local ok, err = pcall(function()
			Game.CityPushOrder(city, OrderTypes.ORDER_CONSTRUCT, chosen.buildingID, false, true, true)
		end)
		g_isAssigningOrder = false
		if not ok then
			g_registry.ClearReplacingOrder(playerID, cityID)
			g_registry.SetExpectedOrder(playerID, cityID, current)
			print("[AutoBuild] CityPushOrder error: " .. tostring(err))
			return false
		end

		persistPlayerState(playerID)
		print(string.format("[AutoBuild] City=%s(id=%d) queued=%s(id=%d) cost=%d advisors=%d replaced=%s",
			tostring(city:GetName()), cityID, tostring(chosen.buildingType), chosen.buildingID,
			chosen.cost, chosen.advisorCount, tostring(current.kind)))
		return true
	end
	return false
end

local function processPlayerCities(playerID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil or not player:IsAlive() then
		return
	end

	local validIDs = {}
	for city in player:Cities() do
		local cityID = city:GetID()
		validIDs[cityID] = true
		if g_registry.IsEnabled(playerID, cityID) then
			if not syncManualOverrideForCity(playerID, city) then
				assignNextBuildingForCity(playerID, city, false)
			end
		end
	end
	if g_registry.PruneMissingCities(playerID, validIDs) then
		persistPlayerState(playerID)
	end
end

local function OnToggleCity(playerID, cityID)
	ensureHydrated(playerID)
	local player = Players[playerID]
	local city = (player ~= nil and type(player.GetCityByID) == "function") and player:GetCityByID(cityID) or nil
	if city == nil or not isCityEligible(city) then
		g_registry.SetEnabled(playerID, cityID, false)
		persistPlayerState(playerID)
		return
	end

	local nowEnabled = g_registry.Toggle(playerID, cityID)
	print(string.format("[AutoBuild] %s for player=%d city=%s(id=%d)",
		nowEnabled and "ENABLED" or "DISABLED", playerID, tostring(city:GetName()), cityID))
	if nowEnabled then
		assignNextBuildingForCity(playerID, city, true)
	else
		persistPlayerState(playerID)
	end
end

local function OnQueryCity(playerID, cityID, outBox)
	if outBox == nil then
		return
	end
	ensureHydrated(playerID)
	local player = Players[playerID]
	local city = (player ~= nil and type(player.GetCityByID) == "function") and player:GetCityByID(cityID) or nil
	if city == nil or not isCityEligible(city) then
		g_registry.SetEnabled(playerID, cityID, false)
		outBox.enabled = false
		return
	end
	syncManualOverrideForCity(playerID, city)
	outBox.enabled = g_registry.IsEnabled(playerID, cityID)
end

local function OnPlayerDoTurn(playerID)
	if Game == nil or playerID ~= Game.GetActivePlayer() then
		return
	end
	processPlayerCities(playerID)
end

local function OnActivePlayerTurnStart()
	if Game == nil then
		return
	end
	processPlayerCities(Game.GetActivePlayer())
end

local function OnCityInfoDirty()
	if g_isAssigningOrder or Game == nil then
		return
	end
	local playerID = Game.GetActivePlayer()
	ensureHydrated(playerID)
	local player = Players[playerID]
	if player == nil or not player:IsAlive() then
		return
	end
	for city in player:Cities() do
		if g_registry.IsEnabled(playerID, city:GetID()) then
			syncManualOverrideForCity(playerID, city)
		end
	end
end

local function OnLoadScreenClose()
	if Game ~= nil then
		ensureHydrated(Game.GetActivePlayer())
	end
end

if GameEvents ~= nil and GameEvents.PlayerDoTurn ~= nil then
	GameEvents.PlayerDoTurn.Add(OnPlayerDoTurn)
end
if Events ~= nil and Events.ActivePlayerTurnStart ~= nil then
	Events.ActivePlayerTurnStart.Add(OnActivePlayerTurnStart)
end
if Events ~= nil and Events.SerialEventCityInfoDirty ~= nil then
	Events.SerialEventCityInfoDirty.Add(OnCityInfoDirty)
end
if Events ~= nil and Events.LoadScreenClose ~= nil then
	Events.LoadScreenClose.Add(OnLoadScreenClose)
end
if LuaEvents ~= nil then
	if LuaEvents.AutoBuild_ToggleCity ~= nil then
		LuaEvents.AutoBuild_ToggleCity.Add(OnToggleCity)
	end
	if LuaEvents.AutoBuild_QueryCity ~= nil then
		LuaEvents.AutoBuild_QueryCity.Add(OnQueryCity)
	end
end
if Game ~= nil and Players ~= nil then
	pcall(function() ensureHydrated(Game.GetActivePlayer()) end)
end
print("[AutoBuild] Loaded and registered (Advisor -> Cheapest Normal Building + Persistence).")
