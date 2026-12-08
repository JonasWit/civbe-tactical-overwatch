using MoonSharp.Interpreter;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// Unit tests for the pure functional Lua persistence serializer (TacticalStateStoreCore.lua).
/// </summary>
public sealed class TacticalStateStoreCoreTests
{
    private static readonly string CoreLuaPath = RepoPaths.ModFile("UI", "InGame", "TacticalStateStoreCore.lua");

    private static Script LoadCore()
    {
        Assert.True(File.Exists(CoreLuaPath), $"TacticalStateStoreCore Lua file not found: {CoreLuaPath}");
        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.DoString(File.ReadAllText(CoreLuaPath));
        return script;
    }

    [Fact]
    public void MergeBlockAndExtractBlockPreserveUnrelatedScriptDataContent()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local original = 'OTHER_MOD:foo=1|bar=2'
            local merged = TacticalStateStoreCore.MergeBlock(original, 'AH=10:A:0')
            local extracted = TacticalStateStoreCore.ExtractBlock(merged)

            -- Updating an existing block replaces only our section and preserves foreign text
            local updated = TacticalStateStoreCore.MergeBlock(merged, 'AH=10:W:1;AB=50:B:9')
            local extracted2 = TacticalStateStoreCore.ExtractBlock(updated)

            -- Preserves prefix and suffix text around an embedded block
            local wrapped = 'PREFIX_' .. merged .. '_SUFFIX'
            local updatedWrapped = TacticalStateStoreCore.MergeBlock(wrapped, 'SO=7:4:5')
            local hasPrefix = string.find(updatedWrapped, 'PREFIX_', 1, true) == 1
            local hasSuffix = string.sub(updatedWrapped, -7) == '_SUFFIX'
            local extractedWrapped = TacticalStateStoreCore.ExtractBlock(updatedWrapped)

            return (string.find(merged, 'OTHER_MOD:foo=1|bar=2', 1, true) ~= nil)
                and (extracted == 'AH=10:A:0')
                and (string.find(updated, 'OTHER_MOD:foo=1|bar=2', 1, true) ~= nil)
                and (extracted2 == 'AH=10:W:1;AB=50:B:9')
                and hasPrefix and hasSuffix and (extractedWrapped == 'SO=7:4:5')
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void EncodeStateAndDecodeStateRoundTripAllFiveSectionsDeterministically()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local state = {
                AH = {
                    [20] = { mode = 'HUNT_WAR', isRetreating = true },
                    [5]  = { mode = 'HUNT_ALIENS', isRetreating = false }
                },
                SL = {
                    [101] = { x = 12, y = 7 }
                },
                SA = {
                    [202] = { x = 3, y = 4, transportID = 999 },
                    [201] = { x = 8, y = 9, transportID = -1 }
                },
                SO = {
                    [303] = { x = 15, y = 16 }
                },
                AB = {
                    [57350] = { expectedOrder = { kind = 'BUILDING', id = 9 } },
                    [24578] = { expectedOrder = { kind = 'IDLE', id = -1 } },
                    [49157] = { expectedOrder = { kind = 'PROCESS', id = 0 } }
                }
            }

            local encoded1 = TacticalStateStoreCore.EncodeState(state)
            local encoded2 = TacticalStateStoreCore.EncodeState(state)
            local decoded = TacticalStateStoreCore.DecodeState(encoded1)

            local deterministic = (encoded1 == encoded2)
            local ahOk = decoded.AH[5] ~= nil and decoded.AH[5].mode == 'HUNT_ALIENS' and decoded.AH[5].isRetreating == false
                and decoded.AH[20] ~= nil and decoded.AH[20].mode == 'HUNT_WAR' and decoded.AH[20].isRetreating == true
            local slOk = decoded.SL[101] ~= nil and decoded.SL[101].x == 12 and decoded.SL[101].y == 7
            local saOk = decoded.SA[202] ~= nil and decoded.SA[202].x == 3 and decoded.SA[202].y == 4 and decoded.SA[202].transportID == 999
                and decoded.SA[201] ~= nil and decoded.SA[201].transportID == -1
            local soOk = decoded.SO[303] ~= nil and decoded.SO[303].x == 15 and decoded.SO[303].y == 16
            local abOk = decoded.AB[57350] ~= nil and decoded.AB[57350].expectedOrder.kind == 'BUILDING' and decoded.AB[57350].expectedOrder.id == 9
                and decoded.AB[24578] ~= nil and decoded.AB[24578].expectedOrder.kind == 'IDLE' and decoded.AB[24578].expectedOrder.id == -1
                and decoded.AB[49157] ~= nil and decoded.AB[49157].expectedOrder.kind == 'PROCESS' and decoded.AB[49157].expectedOrder.id == 0

            return deterministic and ahOk and slOk and saOk and soOk and abOk
        ");
        Assert.True(ok.Boolean);
    }

    [Fact]
    public void DecodeStateIgnoresMalformedOrUnknownTokensWithoutFailing()
    {
        var script = LoadCore();
        var ok = script.DoString(@"
            local dNil = TacticalStateStoreCore.DecodeState(nil)
            local dEmpty = TacticalStateStoreCore.DecodeState('')
            local dCorrupt = TacticalStateStoreCore.DecodeState('UNKNOWN=foo;AH=bad,12:A:1,13:Z:0;AB=nope,77:B:4;SL=abc:1:2,9:3:4')

            local okEmpty = (next(dNil.AH) == nil) and (next(dEmpty.AB) == nil)
            local okAh = (dCorrupt.AH[12] ~= nil and dCorrupt.AH[12].mode == 'HUNT_ALIENS' and dCorrupt.AH[12].isRetreating == true)
                and (dCorrupt.AH[13] == nil)
            local okAb = (dCorrupt.AB[77] ~= nil and dCorrupt.AB[77].expectedOrder.kind == 'BUILDING' and dCorrupt.AB[77].expectedOrder.id == 4)
            local okSl = (dCorrupt.SL[9] ~= nil and dCorrupt.SL[9].x == 3 and dCorrupt.SL[9].y == 4)

            return okEmpty and okAh and okAb and okSl
        ");
        Assert.True(ok.Boolean);
    }
}
