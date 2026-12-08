-------------------------------------------------------------------------------
-- AutoBuildCore.lua
--
-- Purpose:
--   Pure functional decision core for per-city Auto-Build Buildings in CivBE.
--   Selects the next constructible normal building (never Wonders, National
--   Wonders, Units, or Projects), prioritizing Advisor recommendations first
--   and falling back to the cheapest normal building.
--
-- Inputs:
--   Plain Lua snapshot tables; zero CivBE engine globals.
--
-- Guarantees:
--   - World Wonders, National Wonders, and team-limited Wonders are excluded.
--   - Deterministic ordering: advisorCount desc -> cost asc -> buildingID asc.
--   - Manual production changes are detected cleanly without cancelling when
--     a city naturally finishes its auto-built building (IDLE).
-------------------------------------------------------------------------------

AutoBuildCore = AutoBuildCore or {}

function AutoBuildCore.IsNormalBuildingClass(classInfo)
	if classInfo == nil then
		return false
	end
	local maxGlobal = classInfo.MaxGlobalInstances or -1
	local maxPlayer = classInfo.MaxPlayerInstances or -1
	local maxTeam = classInfo.MaxTeamInstances or -1
	return (maxGlobal <= 0) and (maxPlayer ~= 1) and (maxTeam <= 0)
end

local function isBetterBuildingCandidate(a, b)
	if b == nil then
		return true
	end
	local advA = a.advisorCount or 0
	local advB = b.advisorCount or 0
	if advA ~= advB then
		return advA > advB
	end
	local costA = a.cost or 999999
	local costB = b.cost or 999999
	if costA ~= costB then
		return costA < costB
	end
	return (a.buildingID or 0) < (b.buildingID or 0)
end

function AutoBuildCore.SelectNextBuilding(candidates)
	if candidates == nil then
		return nil
	end
	local best = nil
	for _, cand in ipairs(candidates) do
		if cand ~= nil and cand.canConstruct == true and cand.isNormalBuilding == true then
			if isBetterBuildingCandidate(cand, best) then
				best = cand
			end
		end
	end
	return best
end

function AutoBuildCore.CanAutoReplaceOrder(currentOrder)
	if currentOrder == nil or currentOrder.kind == nil then
		return true
	end
	return currentOrder.kind == "IDLE" or currentOrder.kind == "PROCESS"
end

local function ordersEqual(a, b)
	if a == nil or b == nil then
		return false
	end
	return (a.kind == b.kind) and ((a.id or -1) == (b.id or -1))
end

function AutoBuildCore.HasManualProductionOverride(expectedOrder, currentOrder, replacingOrder)
	if currentOrder == nil or currentOrder.kind == nil or currentOrder.kind == "IDLE" then
		return false
	end
	if replacingOrder ~= nil and ordersEqual(replacingOrder, currentOrder) then
		return false
	end
	if expectedOrder == nil or expectedOrder.kind == nil then
		return true
	end
	return not ordersEqual(expectedOrder, currentOrder)
end

function AutoBuildCore.CreateCityRegistry()
	local entriesByPlayer = {}

	local function getPlayerMap(playerID, createIfMissing)
		local map = entriesByPlayer[playerID]
		if map == nil and createIfMissing then
			map = {}
			entriesByPlayer[playerID] = map
		end
		return map
	end

	local function setEnabled(playerID, cityID, enabled, expectedOrder)
		if not enabled then
			local map = getPlayerMap(playerID, false)
			if map ~= nil then
				map[cityID] = nil
			end
			return false
		end
		local map = getPlayerMap(playerID, true)
		map[cityID] = {
			enabled = true,
			expectedOrder = expectedOrder or { kind = "IDLE", id = -1 },
			replacingOrder = nil
		}
		return true
	end

	local function isEnabled(playerID, cityID)
		local map = getPlayerMap(playerID, false)
		return map ~= nil and map[cityID] ~= nil and map[cityID].enabled == true
	end

	local function toggle(playerID, cityID)
		if isEnabled(playerID, cityID) then
			return setEnabled(playerID, cityID, false)
		end
		return setEnabled(playerID, cityID, true)
	end

	local function setExpectedOrder(playerID, cityID, order)
		local map = getPlayerMap(playerID, false)
		if map ~= nil and map[cityID] ~= nil then
			map[cityID].expectedOrder = order or { kind = "IDLE", id = -1 }
		end
	end

	local function getExpectedOrder(playerID, cityID)
		local map = getPlayerMap(playerID, false)
		if map == nil or map[cityID] == nil then
			return nil
		end
		return map[cityID].expectedOrder
	end

	local function setReplacingOrder(playerID, cityID, order)
		local map = getPlayerMap(playerID, false)
		if map ~= nil and map[cityID] ~= nil then
			map[cityID].replacingOrder = order
		end
	end

	local function getReplacingOrder(playerID, cityID)
		local map = getPlayerMap(playerID, false)
		if map == nil or map[cityID] == nil then
			return nil
		end
		return map[cityID].replacingOrder
	end

	local function clearReplacingOrder(playerID, cityID)
		setReplacingOrder(playerID, cityID, nil)
	end

	local function exportEntries(playerID)
		local out = {}
		local map = getPlayerMap(playerID, false)
		if map == nil then
			return out
		end
		for cityID, entry in pairs(map) do
			if entry ~= nil and entry.enabled == true then
				local ord = entry.expectedOrder or { kind = "IDLE", id = -1 }
				out[cityID] = {
					enabled = true,
					expectedOrder = { kind = ord.kind or "IDLE", id = ord.id or -1 }
				}
			end
		end
		return out
	end

	local function importEntries(playerID, entries)
		entriesByPlayer[playerID] = nil
		if type(entries) ~= "table" then
			return
		end
		for cityID, entry in pairs(entries) do
			if entry ~= nil then
				local ord = entry.expectedOrder or { kind = "IDLE", id = -1 }
				setEnabled(playerID, cityID, true, { kind = ord.kind or "IDLE", id = ord.id or -1 })
			end
		end
	end

	local function pruneMissingCities(playerID, validCityIDSet)
		local map = getPlayerMap(playerID, false)
		if map == nil then
			return false
		end
		local changed = false
		for cityID in pairs(map) do
			if validCityIDSet == nil or validCityIDSet[cityID] ~= true then
				map[cityID] = nil
				changed = true
			end
		end
		return changed
	end

	return {
		SetEnabled = setEnabled,
		IsEnabled = isEnabled,
		Toggle = toggle,
		SetExpectedOrder = setExpectedOrder,
		GetExpectedOrder = getExpectedOrder,
		SetReplacingOrder = setReplacingOrder,
		GetReplacingOrder = getReplacingOrder,
		ClearReplacingOrder = clearReplacingOrder,
		ExportEntries = exportEntries,
		ImportEntries = importEntries,
		PruneMissingCities = pruneMissingCities
	}
end

return AutoBuildCore
