-------------------------------------------------------------------------------
-- TacticalStateStore.lua
--
-- Purpose:
--   Thin CivBE engine persistence adapter for saving and restoring custom
--   tactical modes (AutoHunt, SentryOverwatch, AutoBuild) inside .CivBESave.
--
-- Inputs:
--   CivBE globals: Players, Modding (fallback).
--
-- Guarantees:
--   - Primary backend: Players[playerID]:GetScriptData() / SetScriptData(str)
--     with [TOW_V1]...[/TOW_V1] block isolation (works in both unmodded local
--     assets mode and .modinfo mods with AffectsSavedGames=0).
--   - Automatic fallback backend: Modding.OpenSaveData() GetValue/SetValue.
--   - Per-section updates merge atomically so modules never overwrite each other.
--   - Single-init guard per Lua context.
-------------------------------------------------------------------------------

if TacticalStateStoreCore == nil and type(include) == "function" then
	include("TacticalStateStoreCore")
end

if g_TacticalStateStoreLoaded then
	return
end
g_TacticalStateStoreLoaded = true

TacticalStateStore = TacticalStateStore or {}

local SAVE_DB_KEY_PREFIX = "TOW_STATE_V1_P"
local g_loggedBackendByPlayer = {}

local function getPlayerScriptDataBackend(playerID)
	if Players == nil then
		return nil
	end
	local player = Players[playerID]
	if player == nil then
		return nil
	end
	if type(player.GetScriptData) ~= "function" or type(player.SetScriptData) ~= "function" then
		return nil
	end
	return {
		name = "PlayerScriptData",
		readRaw = function()
			local ok, raw = pcall(function() return player:GetScriptData() end)
			return ok and raw or nil
		end,
		writeRaw = function(newRaw)
			local ok, err = pcall(function() player:SetScriptData(newRaw) end)
			if not ok then
				print("[TacticalStateStore] SetScriptData error: " .. tostring(err))
			end
			return ok
		end,
		usesDelimitedBlock = true
	}
end

local function getModdingSaveDataBackend(playerID)
	if Modding == nil or type(Modding.OpenSaveData) ~= "function" then
		return nil
	end
	local okOpen, saveDb = pcall(function() return Modding.OpenSaveData() end)
	if not okOpen or saveDb == nil or type(saveDb.GetValue) ~= "function" or type(saveDb.SetValue) ~= "function" then
		return nil
	end
	local key = SAVE_DB_KEY_PREFIX .. tostring(playerID)
	return {
		name = "ModdingSaveData",
		readRaw = function()
			local ok, val = pcall(function() return saveDb.GetValue(key) end)
			return ok and val or nil
		end,
		writeRaw = function(newRaw)
			local ok, err = pcall(function() saveDb.SetValue(key, newRaw) end)
			if not ok then
				print("[TacticalStateStore] OpenSaveData.SetValue error: " .. tostring(err))
			end
			return ok
		end,
		usesDelimitedBlock = false
	}
end

local function resolveBackend(playerID)
	return getPlayerScriptDataBackend(playerID) or getModdingSaveDataBackend(playerID)
end

local function readFullState(playerID)
	local backend = resolveBackend(playerID)
	if backend == nil then
		return nil, nil
	end
	local raw = backend.readRaw()
	local payload = backend.usesDelimitedBlock and TacticalStateStoreCore.ExtractBlock(raw) or raw
	local state = TacticalStateStoreCore.DecodeState(payload)
	return state, backend, raw
end

function TacticalStateStore.LoadSection(playerID, sectionKey)
	local state, backend = readFullState(playerID)
	if state == nil then
		return nil, nil
	end
	if not g_loggedBackendByPlayer[playerID] then
		g_loggedBackendByPlayer[playerID] = true
		print(string.format("[TacticalStateStore] Player=%d using backend=%s", playerID, tostring(backend.name)))
	end
	return state[sectionKey] or {}, backend.name
end

function TacticalStateStore.SaveSection(playerID, sectionKey, entries)
	local state, backend, raw = readFullState(playerID)
	if state == nil or backend == nil then
		return false
	end
	state[sectionKey] = entries or {}
	local encoded = TacticalStateStoreCore.EncodeState(state)
	local toWrite = backend.usesDelimitedBlock and TacticalStateStoreCore.MergeBlock(raw, encoded) or encoded
	return backend.writeRaw(toWrite)
end

return TacticalStateStore
