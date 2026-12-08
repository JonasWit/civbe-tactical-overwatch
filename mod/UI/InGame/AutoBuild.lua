-------------------------------------------------------------------------------
-- AutoBuild.lua
--
-- Purpose:
--   Thin CivBE engine adapter for per-city Auto-Build Buildings.
--   Automatically queues Advisor-recommended normal buildings first, then
--   falls back to the cheapest constructible normal building. Stops cleanly
--   when no normal buildings remain (staying enabled to resume on new techs)
--   and immediately cancels if the player manually selects different production.
--
-- Inputs:
--   CivBE globals: GameEvents, Events, LuaEvents, Players, Game, GameInfo,
--   OrderTypes, AdvisorTypes.
--
-- Guarantees:
--   - Single listener registration per Lua context.
--   - Re-entrancy guarded so our own Game.CityPushOrder never self-cancels.
--   - Calls Game.SetAdvisorRecommenderCity(city) before querying advisors.
--   - Never queues World Wonders, National Wonders, Units, or Projects.
-------------------------------------------------------------------------------

if AutoBuildCore == nil and type(include) == "function" then
	include("AutoBuildCore")
end

if g_AutoBuildRegistered then
	return
end
g_AutoBuildRegistered = true

local g_registry = AutoBuildCore.CreateCityRegistry()
local g_isAssigningOrder = false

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
		return true
	end

	local expected = g_registry.GetExpectedOrder(playerID, cityID)
	local current = readCurrentProductionOrder(city)
	if AutoBuildCore.HasManualProductionOverride(expected, current) then
		g_registry.SetEnabled(playerID, cityID, false)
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
	if GameInfo == nil or type(GameInfo.Buildings) ~= "function" or GameInfo.BuildingClasses == nil then
		return {}
	end
	if Game ~= nil and type(Game.SetAdvisorRecommenderCity) == "function" then
		pcall(function() Game.SetAdvisorRecommenderCity(city) end)
	end

	local candidates = {}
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
	return candidates
end

local function assignNextBuildingForCity(playerID, city, allowReplaceCurrent)
	if city == nil or not isCityEligible(city) then
		return false
	end
	local cityID = city:GetID()
	local current = readCurrentProductionOrder(city)
	if not allowReplaceCurrent and current.kind ~= "IDLE" then
		return false
	end

	local candidates = collectBuildingCandidates(city)
	local chosen = AutoBuildCore.SelectNextBuilding(candidates)
	if chosen == nil then
		if current.kind == "IDLE" then
			g_registry.SetExpectedOrder(playerID, cityID, { kind = "IDLE", id = -1 })
		else
			g_registry.SetExpectedOrder(playerID, cityID, current)
		end
		return false
	end

	if Game ~= nil and type(Game.CityPushOrder) == "function" and OrderTypes ~= nil and OrderTypes.ORDER_CONSTRUCT ~= nil then
		g_isAssigningOrder = true
		local ok, err = pcall(function()
			Game.CityPushOrder(city, OrderTypes.ORDER_CONSTRUCT, chosen.buildingID, false, true, true)
		end)
		g_isAssigningOrder = false
		if not ok then
			print("[AutoBuild] CityPushOrder error: " .. tostring(err))
			return false
		end
		g_registry.SetExpectedOrder(playerID, cityID, { kind = "BUILDING", id = chosen.buildingID })
		print(string.format("[AutoBuild] City=%s(id=%d) queued=%s(id=%d) cost=%d advisors=%d",
			tostring(city:GetName()), cityID, tostring(chosen.buildingType), chosen.buildingID, chosen.cost, chosen.advisorCount))
		return true
	end
	return false
end

local function processPlayerCities(playerID)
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
	g_registry.PruneMissingCities(playerID, validIDs)
end

local function OnToggleCity(playerID, cityID)
	local player = Players[playerID]
	local city = (player ~= nil and type(player.GetCityByID) == "function") and player:GetCityByID(cityID) or nil
	if city == nil or not isCityEligible(city) then
		g_registry.SetEnabled(playerID, cityID, false)
		return
	end

	local nowEnabled = g_registry.Toggle(playerID, cityID)
	print(string.format("[AutoBuild] %s for player=%d city=%s(id=%d)",
		nowEnabled and "ENABLED" or "DISABLED", playerID, tostring(city:GetName()), cityID))
	if nowEnabled then
		assignNextBuildingForCity(playerID, city, true)
	end
end

local function OnQueryCity(playerID, cityID, outBox)
	if outBox == nil then
		return
	end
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

if GameEvents ~= nil and GameEvents.PlayerDoTurn ~= nil then
	GameEvents.PlayerDoTurn.Add(OnPlayerDoTurn)
end
if Events ~= nil and Events.ActivePlayerTurnStart ~= nil then
	Events.ActivePlayerTurnStart.Add(OnActivePlayerTurnStart)
end
if Events ~= nil and Events.SerialEventCityInfoDirty ~= nil then
	Events.SerialEventCityInfoDirty.Add(OnCityInfoDirty)
end
if LuaEvents ~= nil then
	if LuaEvents.AutoBuild_ToggleCity ~= nil then
		LuaEvents.AutoBuild_ToggleCity.Add(OnToggleCity)
	end
	if LuaEvents.AutoBuild_QueryCity ~= nil then
		LuaEvents.AutoBuild_QueryCity.Add(OnQueryCity)
	end
end
print("[AutoBuild] Loaded and registered (Advisor -> Cheapest Normal Building).")
