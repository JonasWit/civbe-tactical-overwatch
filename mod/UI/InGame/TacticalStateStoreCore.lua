-------------------------------------------------------------------------------
-- TacticalStateStoreCore.lua
--
-- Purpose:
--   Pure functional serialization, deserialization, and delimited ScriptData
--   merging for persisting CivBE tactical modes (AutoHunt, SentryOverwatch,
--   AutoBuild) inside .CivBESave files without clobbering unrelated mod or
--   scenario ScriptData.
--
-- Inputs:
--   Plain Lua strings and section tables; zero CivBE engine globals.
--
-- Guarantees:
--   - Deterministic ASCII encoding sorted by integer entity ID.
--   - Zero loadstring/eval usage; strictly validated numeric & closed-enum parsing.
--   - Malformed or unknown tokens are ignored gracefully without throwing.
--   - Unrelated text outside [TOW_V1]...[/TOW_V1] is preserved verbatim.
-------------------------------------------------------------------------------

TacticalStateStoreCore = TacticalStateStoreCore or {}

local BLOCK_START = "[TOW_V1]"
local BLOCK_END = "[/TOW_V1]"

local ORDER_KIND_TO_CODE = {
	BUILDING = "B",
	IDLE = "I",
	PROCESS = "P",
	UNIT = "U",
	PROJECT = "R"
}

local CODE_TO_ORDER_KIND = {
	B = "BUILDING",
	I = "IDLE",
	P = "PROCESS",
	U = "UNIT",
	R = "PROJECT"
}

local HUNT_MODE_TO_CODE = {
	HUNT_ALIENS = "A",
	HUNT_WAR = "W"
}

local CODE_TO_HUNT_MODE = {
	A = "HUNT_ALIENS",
	W = "HUNT_WAR"
}

local function sortedNumericKeys(tbl)
	local keys = {}
	if tbl == nil then
		return keys
	end
	for k in pairs(tbl) do
		local n = tonumber(k)
		if n ~= nil then
			table.insert(keys, n)
		end
	end
	table.sort(keys)
	return keys
end

local function emptyState()
	return {
		AH = {},
		SL = {},
		SA = {},
		SO = {},
		AB = {}
	}
end

function TacticalStateStoreCore.ExtractBlock(rawText)
	if type(rawText) ~= "string" or rawText == "" then
		return nil
	end
	local sPos, sEnd = string.find(rawText, BLOCK_START, 1, true)
	if sPos == nil then
		return nil
	end
	local ePos = string.find(rawText, BLOCK_END, sEnd + 1, true)
	if ePos == nil then
		return nil
	end
	return string.sub(rawText, sEnd + 1, ePos - 1)
end

function TacticalStateStoreCore.MergeBlock(rawText, payload)
	local base = (type(rawText) == "string") and rawText or ""
	local safePayload = (type(payload) == "string") and payload or ""
	local block = (safePayload ~= "") and (BLOCK_START .. safePayload .. BLOCK_END) or ""

	local sPos, sEnd = string.find(base, BLOCK_START, 1, true)
	if sPos ~= nil then
		local ePos, eEnd = string.find(base, BLOCK_END, sEnd + 1, true)
		if ePos ~= nil then
			return string.sub(base, 1, sPos - 1) .. block .. string.sub(base, eEnd + 1)
		end
	end

	if block == "" then
		return base
	end
	return base .. block
end

function TacticalStateStoreCore.EncodeState(state)
	if type(state) ~= "table" then
		return ""
	end
	local sections = {}

	-- AutoHunt: unitID:A|W:0|1
	local ahItems = {}
	for _, uid in ipairs(sortedNumericKeys(state.AH)) do
		local e = state.AH[uid]
		local modeCode = (e ~= nil) and HUNT_MODE_TO_CODE[e.mode] or nil
		if modeCode ~= nil then
			local retreatFlag = (e.isRetreating == true) and "1" or "0"
			table.insert(ahItems, string.format("%d:%s:%s", uid, modeCode, retreatFlag))
		end
	end
	if #ahItems > 0 then
		table.insert(sections, "AH=" .. table.concat(ahItems, ","))
	end

	-- Persistent Land/Naval Sentry: unitID:x:y
	local slItems = {}
	for _, uid in ipairs(sortedNumericKeys(state.SL)) do
		local e = state.SL[uid]
		if e ~= nil and tonumber(e.x) ~= nil and tonumber(e.y) ~= nil then
			table.insert(slItems, string.format("%d:%d:%d", uid, tonumber(e.x), tonumber(e.y)))
		end
	end
	if #slItems > 0 then
		table.insert(sections, "SL=" .. table.concat(slItems, ","))
	end

	-- Air Overwatch: unitID:x:y:transportID
	local saItems = {}
	for _, uid in ipairs(sortedNumericKeys(state.SA)) do
		local e = state.SA[uid]
		if e ~= nil and tonumber(e.x) ~= nil and tonumber(e.y) ~= nil then
			local tid = tonumber(e.transportID) or -1
			table.insert(saItems, string.format("%d:%d:%d:%d", uid, tonumber(e.x), tonumber(e.y), tid))
		end
	end
	if #saItems > 0 then
		table.insert(sections, "SA=" .. table.concat(saItems, ","))
	end

	-- Orbital Overwatch: unitID:x:y
	local soItems = {}
	for _, uid in ipairs(sortedNumericKeys(state.SO)) do
		local e = state.SO[uid]
		if e ~= nil and tonumber(e.x) ~= nil and tonumber(e.y) ~= nil then
			table.insert(soItems, string.format("%d:%d:%d", uid, tonumber(e.x), tonumber(e.y)))
		end
	end
	if #soItems > 0 then
		table.insert(sections, "SO=" .. table.concat(soItems, ","))
	end

	-- AutoBuild: cityID:B|I|P|U|R:orderID
	local abItems = {}
	for _, cid in ipairs(sortedNumericKeys(state.AB)) do
		local e = state.AB[cid]
		if e ~= nil then
			local ord = e.expectedOrder or { kind = "IDLE", id = -1 }
			local code = ORDER_KIND_TO_CODE[ord.kind] or "I"
			local oid = tonumber(ord.id) or -1
			table.insert(abItems, string.format("%d:%s:%d", cid, code, oid))
		end
	end
	if #abItems > 0 then
		table.insert(sections, "AB=" .. table.concat(abItems, ","))
	end

	return table.concat(sections, ";")
end

local function decodeAhSection(body, out)
	for token in string.gmatch(body, "[^,]+") do
		local uidStr, modeCode, retreatStr = string.match(token, "^(%-?%d+):([A-Z]):([01])$")
		local uid = tonumber(uidStr)
		local mode = CODE_TO_HUNT_MODE[modeCode]
		if uid ~= nil and mode ~= nil then
			out[uid] = { mode = mode, isRetreating = (retreatStr == "1") }
		end
	end
end

local function decodePosSection(body, out)
	for token in string.gmatch(body, "[^,]+") do
		local uidStr, xStr, yStr = string.match(token, "^(%-?%d+):(%-?%d+):(%-?%d+)$")
		local uid, x, y = tonumber(uidStr), tonumber(xStr), tonumber(yStr)
		if uid ~= nil and x ~= nil and y ~= nil then
			out[uid] = { x = x, y = y, transportID = -1 }
		end
	end
end

local function decodeAirSection(body, out)
	for token in string.gmatch(body, "[^,]+") do
		local uidStr, xStr, yStr, tStr = string.match(token, "^(%-?%d+):(%-?%d+):(%-?%d+):(%-?%d+)$")
		local uid, x, y, tid = tonumber(uidStr), tonumber(xStr), tonumber(yStr), tonumber(tStr)
		if uid ~= nil and x ~= nil and y ~= nil and tid ~= nil then
			out[uid] = { x = x, y = y, transportID = tid }
		end
	end
end

local function decodeAbSection(body, out)
	for token in string.gmatch(body, "[^,]+") do
		local cidStr, kindCode, oidStr = string.match(token, "^(%-?%d+):([A-Z]):(%-?%d+)$")
		local cid, oid = tonumber(cidStr), tonumber(oidStr)
		local kind = CODE_TO_ORDER_KIND[kindCode]
		if cid ~= nil and oid ~= nil and kind ~= nil then
			out[cid] = {
				enabled = true,
				expectedOrder = { kind = kind, id = oid }
			}
		end
	end
end

local SECTION_DECODERS = {
	AH = decodeAhSection,
	SL = decodePosSection,
	SA = decodeAirSection,
	SO = decodePosSection,
	AB = decodeAbSection
}

function TacticalStateStoreCore.DecodeState(payload)
	local state = emptyState()
	if type(payload) ~= "string" or payload == "" then
		return state
	end
	for section in string.gmatch(payload, "[^;]+") do
		local key, body = string.match(section, "^([A-Z]+)=(.*)$")
		local decoder = (key ~= nil) and SECTION_DECODERS[key] or nil
		if decoder ~= nil and body ~= nil and body ~= "" then
			decoder(body, state[key])
		end
	end
	return state
end

return TacticalStateStoreCore
