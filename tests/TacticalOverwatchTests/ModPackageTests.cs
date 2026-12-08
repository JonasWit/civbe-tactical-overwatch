using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace TacticalOverwatchTests;

/// <summary>
/// Verifies the built CivBE .modinfo package, MD5 checksums, VFS import flags,
/// InGameUIAddin entry points, bilingual localization coverage, and release ZIP archive.
/// </summary>
public sealed class ModPackageTests
{
    private const string RisingTideDlcId = "54D2B257-C591-4045-8F17-A69F033166C7";

    [Fact]
    public void GivenBuiltModPackage_WhenModInfoParsed_ThenPropertiesAndRisingTideDependencyAreValid()
    {
        Assert.True(File.Exists(RepoPaths.ModInfoPath), $"Missing .modinfo at {RepoPaths.ModInfoPath}");
        var doc = XDocument.Load(RepoPaths.ModInfoPath);
        var root = doc.Root;
        Assert.NotNull(root);
        Assert.Equal("Mod", root!.Name.LocalName);
        Assert.False(string.IsNullOrWhiteSpace(root.Attribute("id")?.Value));
        Assert.Equal("4", root.Attribute("version")?.Value);

        var props = root.Element("Properties");
        Assert.NotNull(props);
        Assert.Equal("1", props!.Element("SupportsSinglePlayer")?.Value);
        Assert.Equal("0", props.Element("SupportsMultiplayer")?.Value);
        Assert.Equal("0", props.Element("AffectsSavedGames")?.Value);
        Assert.Equal("JonasWit", props.Element("Authors")?.Value);

        var dlcDep = root.Element("Dependencies")?.Elements("Dlc")
            .FirstOrDefault(e => string.Equals(e.Attribute("id")?.Value, RisingTideDlcId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(dlcDep);
    }

    [Fact]
    public void GivenBuiltModPackage_WhenFilesAudited_ThenEveryFileExistsWithMatchingMd5AndCorrectImportAndEntryPoints()
    {
        Assert.True(File.Exists(RepoPaths.ModInfoPath), $"Missing .modinfo at {RepoPaths.ModInfoPath}");
        var doc = XDocument.Load(RepoPaths.ModInfoPath);
        var root = doc.Root!;

        var files = root.Element("Files")?.Elements("File").ToList() ?? [];
        Assert.NotEmpty(files);

        var importByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileElem in files)
        {
            var relPath = fileElem.Value.Trim();
            var expectedMd5 = fileElem.Attribute("md5")?.Value?.Trim();
            var importFlag = fileElem.Attribute("import")?.Value?.Trim();
            Assert.False(string.IsNullOrWhiteSpace(relPath));
            Assert.False(string.IsNullOrWhiteSpace(expectedMd5));
            Assert.False(string.IsNullOrWhiteSpace(importFlag));

            var fullPath = Path.Combine(RepoPaths.StagedModRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Listed file missing from staged mod: {relPath}");

            using var stream = File.OpenRead(fullPath);
            var actualMd5 = Convert.ToHexString(MD5.HashData(stream));
            Assert.Equal(expectedMd5, actualMd5, ignoreCase: true);

            importByPath[relPath] = importFlag!;
        }

        // VFS overrides / Lua includes must have import="1"
        Assert.Equal("1", importByPath["UI/InGame/TacticalStateStoreCore.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/TacticalStateStore.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/SentryOverwatchCore.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/AutoHuntCore.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/AutoBuildCore.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/WorldView/UnitPanel.lua"]);
        Assert.Equal("1", importByPath["UI/InGame/CityView/CityView.xml"]);
        Assert.Equal("1", importByPath["UI/InGame/CityView/CityView.lua"]);

        // Entry points and UpdateDatabase XMLs must have import="0"
        Assert.Equal("0", importByPath["UI/InGame/SentryOverwatch.lua"]);
        Assert.Equal("0", importByPath["UI/InGame/AutoHunt.lua"]);
        Assert.Equal("0", importByPath["UI/InGame/AutoBuild.lua"]);
        Assert.Equal("0", importByPath["Text/ModText_en_US.xml"]);
        Assert.Equal("0", importByPath["Text/ModText_pl_PL.xml"]);

        // InGame.lua must NOT be overridden — we use InGameUIAddin instead
        Assert.DoesNotContain(importByPath.Keys, k => k.EndsWith("InGame.lua", StringComparison.OrdinalIgnoreCase));

        // Verify InGameUIAddin entry points
        var entryPoints = root.Element("EntryPoints")?.Elements("EntryPoint")
            .Where(e => e.Attribute("type")?.Value == "InGameUIAddin")
            .Select(e => e.Attribute("file")?.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        Assert.Contains("UI/InGame/SentryOverwatch.lua", entryPoints);
        Assert.Contains("UI/InGame/AutoHunt.lua", entryPoints);
        Assert.Contains("UI/InGame/AutoBuild.lua", entryPoints);

        // Verify UpdateDatabase actions for both localization XMLs
        var dbUpdates = root.Element("Actions")?.Element("OnModActivated")?.Elements("UpdateDatabase")
            .Select(e => e.Value.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        Assert.Contains("Text/ModText_en_US.xml", dbUpdates);
        Assert.Contains("Text/ModText_pl_PL.xml", dbUpdates);
    }

    [Fact]
    public void GivenLocalizedUnitPanel_WhenAllCustomTextKeysChecked_ThenEveryKeyExistsInBothEnglishAndPolishXmls()
    {
        var unitPanelText = File.ReadAllText(RepoPaths.ModFile("UI", "InGame", "WorldView", "UnitPanel.lua"));
        var cityViewLuaText = File.ReadAllText(RepoPaths.ModFile("UI", "InGame", "CityView", "CityView.lua"));
        var cityViewXmlText = File.ReadAllText(RepoPaths.ModFile("UI", "InGame", "CityView", "CityView.xml"));
        var combinedUiText = unitPanelText + "\n" + cityViewLuaText + "\n" + cityViewXmlText;
        var referencedKeys = Regex.Matches(combinedUiText, @"TXT_KEY_TOW_[A-Z0-9_]+")
            .Select(m => m.Value)
            .Distinct()
            .ToList();

        Assert.NotEmpty(referencedKeys);

        var enKeys = ReadLocaleTags(RepoPaths.ModFile("Text", "ModText_en_US.xml"), "Language_en_US");
        var plKeys = ReadLocaleTags(RepoPaths.ModFile("Text", "ModText_pl_PL.xml"), "Language_pl_PL");

        foreach (var key in referencedKeys)
        {
            Assert.True(enKeys.TryGetValue(key, out var enVal) && !string.IsNullOrWhiteSpace(enVal),
                $"Missing or empty English translation for {key}");
            Assert.True(plKeys.TryGetValue(key, out var plVal) && !string.IsNullOrWhiteSpace(plVal),
                $"Missing or empty Polish translation for {key}");
        }
    }

    [Fact]
    public void GivenReleaseArchive_WhenInspected_ThenZipContainsRootModFolderWithModInfoAndAllFiles()
    {
        Assert.True(File.Exists(RepoPaths.ReleaseZipPath), $"Missing release zip at {RepoPaths.ReleaseZipPath}");
        using var zip = ZipFile.OpenRead(RepoPaths.ReleaseZipPath);
        var entries = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("CivBE Tactical Overwatch (v 4)/CivBE Tactical Overwatch (v 4).modinfo", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/TacticalStateStoreCore.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/TacticalStateStore.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/SentryOverwatchCore.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/SentryOverwatch.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/AutoHuntCore.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/AutoHunt.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/AutoBuildCore.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/AutoBuild.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/WorldView/UnitPanel.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/CityView/CityView.xml", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/UI/InGame/CityView/CityView.lua", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/Text/ModText_en_US.xml", entries);
        Assert.Contains("CivBE Tactical Overwatch (v 4)/Text/ModText_pl_PL.xml", entries);
    }

    private static Dictionary<string, string> ReadLocaleTags(string xmlPath, string tableElementName)
    {
        Assert.True(File.Exists(xmlPath), $"Missing locale file: {xmlPath}");
        var doc = XDocument.Load(xmlPath);
        var table = doc.Root?.Element(tableElementName);
        Assert.NotNull(table);

        return table!.Elements("Row")
            .ToDictionary(
                r => r.Attribute("Tag")!.Value,
                r => r.Element("Text")?.Value ?? string.Empty,
                StringComparer.Ordinal);
    }
}
