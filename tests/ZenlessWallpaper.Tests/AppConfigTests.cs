using System.Text.Json;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Settings;

namespace ZenlessWallpaper.Tests;

public sealed class AppConfigTests
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    [Fact]
    public void DefaultConfig_ReturnsDefaultFrontAndBackLayers_AndNormalizeStripsDefaults()
    {
        var config = new AppConfig();

        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\display9"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\display9"));
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer("   "));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(""));

        config.FrontLayers[@"\\.\DISPLAY1"] = LayerVariant.C0;
        config.FrontLayers[@"\\.\display2"] = LayerVariant.C0;
        config.BackLayers[@"\\.\DISPLAY1"] = LayerVariant.C3;
        config.BackLayers[@"\\.\display2"] = LayerVariant.C3;

        config.Normalize();

        Assert.Empty(config.FrontLayers);
        Assert.Empty(config.BackLayers);
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY1"));
    }

    [Fact]
    public void SetFrontAndBackLayer_TrimsKeys_StoresNonDefaults_AndRemovesWhenResetToDefault()
    {
        var config = new AppConfig();

        config.SetFrontLayer("   ", LayerVariant.C6);
        config.SetBackLayer("", LayerVariant.C0);
        Assert.Empty(config.FrontLayers);
        Assert.Empty(config.BackLayers);

        config.SetFrontLayer(@"  \\.\DISPLAY1  ", LayerVariant.C3);
        config.SetBackLayer(@"  \\.\DISPLAY1  ", LayerVariant.C6);

        Assert.True(config.FrontLayers.TryGetValue(@"\\.\DISPLAY1", out var front));
        Assert.Equal(LayerVariant.C3, front);
        Assert.DoesNotContain(@"  \\.\DISPLAY1  ", config.FrontLayers.Keys);
        Assert.Equal(LayerVariant.C3, config.GetFrontLayer(@"\\.\display1"));

        Assert.True(config.BackLayers.TryGetValue(@"\\.\DISPLAY1", out var back));
        Assert.Equal(LayerVariant.C6, back);
        Assert.DoesNotContain(@"  \\.\DISPLAY1  ", config.BackLayers.Keys);
        Assert.Equal(LayerVariant.C6, config.GetBackLayer(@"\\.\display1"));

        // Resetting with mixed casing and whitespace removes the key.
        config.SetFrontLayer(@" \\.\display1 ", AppConfig.DefaultFrontLayer);
        config.SetBackLayer(@" \\.\display1 ", AppConfig.DefaultBackLayer);

        Assert.Empty(config.FrontLayers);
        Assert.Empty(config.BackLayers);
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY1"));
    }

    [Fact]
    public void LegacyC6StyleMigration_PopulatesDisplay1AndDisplay2_AndClearsLegacyPropertyOnSave()
    {
        const string legacyJson = """
            {
              "version": 1,
              "c6Style": {
                "\\\\.\\DISPLAY1": true,
                "\\\\.\\DISPLAY2": false
              }
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(legacyJson, ConfigJsonOptions);
        Assert.NotNull(config);

        config!.Normalize();

        Assert.Equal(LayerVariant.C3, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C6, config.GetBackLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY2"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY2"));

        Assert.Equal(LayerVariant.C3, config.FrontLayers[@"\\.\DISPLAY1"]);
        Assert.Equal(LayerVariant.C6, config.BackLayers[@"\\.\DISPLAY1"]);
        Assert.False(config.FrontLayers.ContainsKey(@"\\.\DISPLAY2"));
        Assert.False(config.BackLayers.ContainsKey(@"\\.\DISPLAY2"));
        Assert.Null(config.LegacyC6Style);

        var reserialized = JsonSerializer.Serialize(config, ConfigJsonOptions);
        Assert.DoesNotContain("c6Style", reserialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplicitFrontAndBackLayers_IncludingExplicitDefaults_AreNotOverwrittenByLegacyC6Style()
    {
        const string json = """
            {
              "version": 1,
              "frontLayers": {
                "\\\\.\\DISPLAY1": "C0",
                "\\\\.\\DISPLAY2": "C6"
              },
              "backLayers": {
                "\\\\.\\DISPLAY1": "C3",
                "\\\\.\\DISPLAY3": "C0"
              },
              "c6Style": {
                "\\\\.\\DISPLAY1": true,
                "\\\\.\\DISPLAY2": true,
                "\\\\.\\DISPLAY3": true
              }
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)!;
        config.Normalize();

        // DISPLAY1 had explicit C0/C3, so c6Style=true must NOT flip it to C3/C6.
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY1"));

        // DISPLAY2 had explicit Front=C6, unspecified Back -> Back migrates to C6.
        Assert.Equal(LayerVariant.C6, config.GetFrontLayer(@"\\.\DISPLAY2"));
        Assert.Equal(LayerVariant.C6, config.GetBackLayer(@"\\.\DISPLAY2"));

        // DISPLAY3 had unspecified Front, explicit Back=C0 -> Front migrates to C3, Back stays C0.
        Assert.Equal(LayerVariant.C3, config.GetFrontLayer(@"\\.\DISPLAY3"));
        Assert.Equal(LayerVariant.C0, config.GetBackLayer(@"\\.\DISPLAY3"));

        Assert.Null(config.LegacyC6Style);
    }

    [Fact]
    public void InvalidEnumValues_FallBackToDefaults_InGettersAndNormalize()
    {
        var config = new AppConfig
        {
            FrontLayers =
            {
                [@"\\.\DISPLAY1"] = (LayerVariant)99,
                [@"\\.\DISPLAY2"] = LayerVariant.C6,
            },
            BackLayers =
            {
                [@"\\.\DISPLAY1"] = (LayerVariant)(-1),
                [@"\\.\DISPLAY2"] = LayerVariant.C0,
            },
        };

        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, config.GetBackLayer(@"\\.\DISPLAY1"));

        config.Normalize();

        Assert.False(config.FrontLayers.ContainsKey(@"\\.\DISPLAY1"));
        Assert.False(config.BackLayers.ContainsKey(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C6, config.GetFrontLayer(@"\\.\DISPLAY2"));
        Assert.Equal(LayerVariant.C0, config.GetBackLayer(@"\\.\DISPLAY2"));

        // Numeric invalid enum values in JSON also normalize cleanly.
        const string jsonWithInvalidNumbers = """
            {
              "frontLayers": { "\\\\.\\DISPLAY1": 99 },
              "backLayers": { "\\\\.\\DISPLAY1": 42 }
            }
            """;
        var deserialized = JsonSerializer.Deserialize<AppConfig>(jsonWithInvalidNumbers, ConfigJsonOptions)!;
        Assert.Equal(LayerVariant.C0, deserialized.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C3, deserialized.GetBackLayer(@"\\.\DISPLAY1"));
        deserialized.Normalize();
        Assert.Empty(deserialized.FrontLayers);
        Assert.Empty(deserialized.BackLayers);
    }

    [Fact]
    public void Clone_CreatesIndependentCaseInsensitiveDictionaries()
    {
        var original = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
            FrontLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C3 },
            BackLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C6 },
            LegacyC6Style = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\\.\DISPLAY1"] = true,
            },
        };

        var clone = original.Clone();

        Assert.Equal("Anby", clone.Assignments[@"\\.\display1"]);
        Assert.Equal(LayerVariant.C3, clone.FrontLayers[@"\\.\display1"]);
        Assert.Equal(LayerVariant.C6, clone.BackLayers[@"\\.\display1"]);
        Assert.True(clone.LegacyC6Style![@"\\.\display1"]);

        clone.Assignments[@"\\.\display1"] = "Nicole";
        clone.FrontLayers[@"\\.\display1"] = LayerVariant.C6;
        clone.BackLayers[@"\\.\display1"] = LayerVariant.C0;
        clone.LegacyC6Style[@"\\.\display1"] = false;

        Assert.Equal("Anby", original.Assignments[@"\\.\DISPLAY1"]);
        Assert.Equal(LayerVariant.C3, original.FrontLayers[@"\\.\DISPLAY1"]);
        Assert.Equal(LayerVariant.C6, original.BackLayers[@"\\.\DISPLAY1"]);
        Assert.True(original.LegacyC6Style[@"\\.\DISPLAY1"]);
    }

    [Fact]
    public void ConfigEquals_And_LayerDictionariesEqual_TreatAbsentAndDefaultAsEqual_AndDetectChanges()
    {
        var empty = new AppConfig();
        var explicitDefaults = new AppConfig
        {
            FrontLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C0 },
            BackLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C3 },
        };

        Assert.True(SettingsWindow.ConfigEquals(empty, explicitDefaults));
        Assert.True(SettingsWindow.ConfigEquals(explicitDefaults, empty));
        Assert.True(SettingsWindow.LayerDictionariesEqual(
            empty.FrontLayers,
            explicitDefaults.FrontLayers,
            AppConfig.DefaultFrontLayer));
        Assert.True(SettingsWindow.LayerDictionariesEqual(
            null,
            explicitDefaults.FrontLayers,
            AppConfig.DefaultFrontLayer));

        var frontChanged = empty.Clone();
        frontChanged.SetFrontLayer(@"\\.\DISPLAY1", LayerVariant.C3);
        Assert.False(SettingsWindow.ConfigEquals(empty, frontChanged));
        Assert.False(SettingsWindow.LayerDictionariesEqual(
            empty.FrontLayers,
            frontChanged.FrontLayers,
            AppConfig.DefaultFrontLayer));

        var backChanged = empty.Clone();
        backChanged.SetBackLayer(@"\\.\DISPLAY1", LayerVariant.C6);
        Assert.False(SettingsWindow.ConfigEquals(empty, backChanged));
        Assert.False(SettingsWindow.LayerDictionariesEqual(
            empty.BackLayers,
            backChanged.BackLayers,
            AppConfig.DefaultBackLayer));

        var sameNonDefaults = new AppConfig
        {
            FrontLayers = { [@"\\.\display1"] = LayerVariant.C6 },
            BackLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C0 },
        };
        var sameNonDefaultsOtherCase = new AppConfig
        {
            FrontLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C6 },
            BackLayers = { [@"\\.\display1"] = LayerVariant.C0 },
        };
        Assert.True(SettingsWindow.ConfigEquals(sameNonDefaults, sameNonDefaultsOtherCase));
    }

    [Theory]
    [InlineData("\"C4\"")]
    [InlineData("null")]
    [InlineData("{ \"nested\": \"C6\" }")]
    [InlineData("[\"C3\", 2]")]
    [InlineData("true")]
    [InlineData("1.5")]
    public void LenientLayerVariantJson_UnknownOrUnexpectedTokens_PreserveSiblingProperties(string invalidToken)
    {
        var json = $$"""
            {
              "version": 1,
              "radiusDips": 340,
              "assignments": {
                "\\\\.\\DISPLAY1": "Anby"
              },
              "frontLayers": {
                "\\\\.\\DISPLAY1": {{invalidToken}},
                "\\\\.\\DISPLAY2": "C6"
              },
              "backLayers": {
                "\\\\.\\DISPLAY1": {{invalidToken}},
                "\\\\.\\DISPLAY3": "c0"
              },
              "startWithWindows": true
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions);
        Assert.NotNull(config);
        config!.Normalize();

        Assert.Equal(9.0, config.RadiusUnits);
        Assert.Equal("Anby", config.Assignments[@"\\.\DISPLAY1"]);
        Assert.True(config.StartWithWindows);

        // Unknown / unexpected front layer falls back to C0 (stripped as default), while valid sibling survives.
        Assert.Equal(LayerVariant.C0, config.GetFrontLayer(@"\\.\DISPLAY1"));
        Assert.False(config.FrontLayers.ContainsKey(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C6, config.GetFrontLayer(@"\\.\DISPLAY2"));

        // Unknown / unexpected back layer parses as C0 without breaking sibling parsing.
        Assert.Equal(LayerVariant.C0, config.GetBackLayer(@"\\.\DISPLAY1"));
        Assert.Equal(LayerVariant.C0, config.GetBackLayer(@"\\.\DISPLAY3"));
    }

    [Fact]
    public void Clone_HandlesNullDictionaries_FromCodeOrNullJsonProperties()
    {
        var withNulls = new AppConfig
        {
            Assignments = null!,
            FrontLayers = null!,
            BackLayers = null!,
            LegacyC6Style = null,
        };

        var clonedFromCode = withNulls.Clone();
        Assert.NotNull(clonedFromCode.Assignments);
        Assert.NotNull(clonedFromCode.FrontLayers);
        Assert.NotNull(clonedFromCode.BackLayers);
        Assert.Empty(clonedFromCode.Assignments);
        Assert.Empty(clonedFromCode.FrontLayers);
        Assert.Empty(clonedFromCode.BackLayers);
        Assert.Null(clonedFromCode.LegacyC6Style);

        // Verify newly created dictionaries use OrdinalIgnoreCase.
        clonedFromCode.Assignments[@"\\.\DISPLAY1"] = "Anby";
        clonedFromCode.FrontLayers[@"\\.\DISPLAY1"] = LayerVariant.C3;
        clonedFromCode.BackLayers[@"\\.\DISPLAY1"] = LayerVariant.C6;
        Assert.Equal("Anby", clonedFromCode.Assignments[@"\\.\display1"]);
        Assert.Equal(LayerVariant.C3, clonedFromCode.FrontLayers[@"\\.\display1"]);
        Assert.Equal(LayerVariant.C6, clonedFromCode.BackLayers[@"\\.\display1"]);

        const string nullPropsJson = """
            {
              "assignments": null,
              "frontLayers": null,
              "backLayers": null,
              "c6Style": null
            }
            """;
        var deserialized = JsonSerializer.Deserialize<AppConfig>(nullPropsJson, ConfigJsonOptions)!;
        var clonedFromJson = deserialized.Clone();
        Assert.NotNull(clonedFromJson.Assignments);
        Assert.NotNull(clonedFromJson.FrontLayers);
        Assert.NotNull(clonedFromJson.BackLayers);
        Assert.Null(clonedFromJson.LegacyC6Style);
    }

    [Fact]
    public void Normalize_IsIdempotent_AfterMigratingLegacyC6Style()
    {
        const string json = """
            {
              "version": 0,
              "libraryFolder": "  C:\\Wallpapers  ",
              "radiusDips": 9999,
              "edgeBlurDips": -5,
              "trailSpeed": 3.0,
              "assignments": {
                "  \\\\.\\DISPLAY1  ": "  Anby  "
              },
              "frontLayers": {
                "\\\\.\\DISPLAY2": "C6"
              },
              "backLayers": {
                "\\\\.\\DISPLAY3": "C0"
              },
              "c6Style": {
                "\\\\.\\DISPLAY1": true,
                "\\\\.\\DISPLAY2": true,
                "\\\\.\\DISPLAY3": true,
                "\\\\.\\DISPLAY4": false
              }
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)!;

        config.Normalize();

        var afterFirst = config.Clone();
        Assert.Null(config.LegacyC6Style);
        Assert.Equal(new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = LayerVariant.C3,
            [@"\\.\DISPLAY2"] = LayerVariant.C6,
            [@"\\.\DISPLAY3"] = LayerVariant.C3,
        }, config.FrontLayers);
        Assert.Equal(new Dictionary<string, LayerVariant>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = LayerVariant.C6,
            [@"\\.\DISPLAY2"] = LayerVariant.C6,
            [@"\\.\DISPLAY3"] = LayerVariant.C0,
        }, config.BackLayers);

        config.Normalize();

        Assert.Null(config.LegacyC6Style);
        Assert.Equal(afterFirst.Version, config.Version);
        Assert.Equal(afterFirst.LibraryFolder, config.LibraryFolder);
        Assert.Equal(afterFirst.RadiusUnits, config.RadiusUnits);
        Assert.Equal(afterFirst.EdgeBlurUnits, config.EdgeBlurUnits);
        Assert.Equal(afterFirst.TrailSpeed, config.TrailSpeed);
        Assert.Equal(afterFirst.Assignments, config.Assignments);
        Assert.Equal(afterFirst.FrontLayers, config.FrontLayers);
        Assert.Equal(afterFirst.BackLayers, config.BackLayers);
        Assert.True(SettingsWindow.ConfigEquals(afterFirst, config));
    }

    [Fact]
    public void MonitorDiagonalInches_GetAndSet_NormalizesKeys_ClampsRounds_AndRemovesDefaultsOrInvalid()
    {
        var config = new AppConfig();

        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\DISPLAY1"));
        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches(null!));
        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches("   "));

        // Blank device names are ignored on write.
        config.SetMonitorDiagonalInches(null!, 32.0);
        config.SetMonitorDiagonalInches("   ", 32.0);
        Assert.Empty(config.MonitorDiagonalInches);

        // Trims keys, rounds to 2 decimals, and looks up case-insensitively.
        config.SetMonitorDiagonalInches(@"  \\.\DISPLAY1  ", 31.546);
        Assert.True(config.MonitorDiagonalInches.TryGetValue(@"\\.\DISPLAY1", out var stored));
        Assert.Equal(31.55, stored);
        Assert.DoesNotContain(@"  \\.\DISPLAY1  ", config.MonitorDiagonalInches.Keys);
        Assert.Equal(31.55, config.GetMonitorDiagonalInches(@"\\.\display1"));
        Assert.Equal(31.55, config.GetMonitorDiagonalInches(@"  \\.\display1  "));

        // Clamps out-of-range values on set and on direct dictionary reads.
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY2", 2.0);
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY3", 200.0);
        Assert.Equal(AppConfig.MinMonitorDiagonalInches, config.MonitorDiagonalInches[@"\\.\DISPLAY2"]);
        Assert.Equal(AppConfig.MaxMonitorDiagonalInches, config.MonitorDiagonalInches[@"\\.\DISPLAY3"]);

        config.MonitorDiagonalInches[@"\\.\DISPLAY4"] = 1.0;
        config.MonitorDiagonalInches[@"\\.\DISPLAY5"] = 999.0;
        config.MonitorDiagonalInches[@"\\.\DISPLAY6"] = double.NaN;
        config.MonitorDiagonalInches[@"\\.\DISPLAY7"] = -10.0;
        Assert.Equal(AppConfig.MinMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\DISPLAY4"));
        Assert.Equal(AppConfig.MaxMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\DISPLAY5"));
        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\DISPLAY6"));
        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\DISPLAY7"));

        // Setting default (including values rounding to 27.0) or invalid/non-positive removes the key.
        config.SetMonitorDiagonalInches(@" \\.\display1 ", AppConfig.DefaultMonitorDiagonalInches);
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY1"));

        config.SetMonitorDiagonalInches(@"\\.\DISPLAY1", 27.004);
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY1"));

        config.SetMonitorDiagonalInches(@"\\.\DISPLAY2", null);
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY3", double.NaN);
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY4", double.PositiveInfinity);
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY5", 0.0);
        config.SetMonitorDiagonalInches(@"\\.\DISPLAY6", -24.0);
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY2"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY3"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY4"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY5"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY6"));
    }

    [Fact]
    public void Normalize_And_Clone_HandleMonitorDiagonalInchesIndependently()
    {
        var config = new AppConfig
        {
            MonitorDiagonalInches = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["   "] = 24.0,
                [@"  \\.\DISPLAY1  "] = 23.996,
                [@"\\.\DISPLAY2"] = 3.5,
                [@"\\.\DISPLAY3"] = 150.0,
                [@"\\.\DISPLAY4"] = 27.0,
                [@"\\.\DISPLAY5"] = 27.004,
                [@"\\.\DISPLAY6"] = double.NaN,
                [@"\\.\DISPLAY7"] = -15.0,
                [@"\\.\DISPLAY8"] = double.PositiveInfinity,
                [@"\\.\DISPLAY9"] = 31.546,
            },
        };

        config.Normalize();

        Assert.Equal(StringComparer.OrdinalIgnoreCase, config.MonitorDiagonalInches.Comparer);
        Assert.Equal(4, config.MonitorDiagonalInches.Count);
        Assert.Equal(24.0, config.MonitorDiagonalInches[@"\\.\display1"]);
        Assert.Equal(AppConfig.MinMonitorDiagonalInches, config.MonitorDiagonalInches[@"\\.\DISPLAY2"]);
        Assert.Equal(AppConfig.MaxMonitorDiagonalInches, config.MonitorDiagonalInches[@"\\.\DISPLAY3"]);
        Assert.Equal(31.55, config.MonitorDiagonalInches[@"\\.\DISPLAY9"]);
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY4"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY5"));

        var clone = config.Clone();
        Assert.Equal(StringComparer.OrdinalIgnoreCase, clone.MonitorDiagonalInches.Comparer);
        Assert.Equal(31.55, clone.MonitorDiagonalInches[@"\\.\display9"]);

        clone.SetMonitorDiagonalInches(@"\\.\display9", 34.0);
        clone.SetMonitorDiagonalInches(@"\\.\DISPLAY10", 42.0);
        Assert.Equal(31.55, config.GetMonitorDiagonalInches(@"\\.\DISPLAY9"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"\\.\DISPLAY10"));

        // Null MonitorDiagonalInches clones into an empty case-insensitive dictionary.
        config.MonitorDiagonalInches = null!;
        var clonedFromNull = config.Clone();
        Assert.NotNull(clonedFromNull.MonitorDiagonalInches);
        Assert.Empty(clonedFromNull.MonitorDiagonalInches);
        clonedFromNull.MonitorDiagonalInches[@"\\.\DISPLAY1"] = 24.0;
        Assert.Equal(24.0, clonedFromNull.MonitorDiagonalInches[@"\\.\display1"]);
    }

    [Fact]
    public void LegacyRadiusAndEdgeBlurDipsMigration_MigratesLegacyOnly_ClearsAndOmitsOnSave_AndIsIdempotent()
    {
        const string legacyJson = """
            {
              "version": 1,
              "radiusDips": 200,
              "edgeBlurDips": 16
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(legacyJson, ConfigJsonOptions)!;

        // Cloning before Normalize preserves unmigrated backing fields so the clone also migrates.
        var preNormalizeClone = config.Clone();

        config.Normalize();
        Assert.Equal(5.3, config.RadiusUnits);
        Assert.Equal(0.42, config.EdgeBlurUnits);
        Assert.Null(config.LegacyRadiusDips);
        Assert.Null(config.LegacyEdgeBlurDips);

        var afterFirst = config.Clone();
        config.Normalize();
        Assert.Equal(afterFirst.RadiusUnits, config.RadiusUnits);
        Assert.Equal(afterFirst.EdgeBlurUnits, config.EdgeBlurUnits);
        Assert.Null(config.LegacyRadiusDips);
        Assert.Null(config.LegacyEdgeBlurDips);

        var reserialized = JsonSerializer.Serialize(config, ConfigJsonOptions);
        Assert.DoesNotContain("radiusDips", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("edgeBlurDips", reserialized, StringComparison.OrdinalIgnoreCase);

        preNormalizeClone.Normalize();
        Assert.Equal(5.3, preNormalizeClone.RadiusUnits);
        Assert.Equal(0.42, preNormalizeClone.EdgeBlurUnits);
    }

    [Fact]
    public void ExplicitRadiusAndEdgeBlurUnits_IncludingDefaults_AreNotOverwrittenByLegacyDips()
    {
        const string explicitDefaultsJson = """
            {
              "version": 1,
              "radiusUnits": 5.0,
              "edgeBlurUnits": 0.4,
              "radiusDips": 340,
              "edgeBlurDips": 30
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(explicitDefaultsJson, ConfigJsonOptions)!;
        config.Normalize();

        Assert.Equal(AppConfig.DefaultRadiusUnits, config.RadiusUnits);
        Assert.Equal(AppConfig.DefaultEdgeBlurUnits, config.EdgeBlurUnits);
        Assert.Null(config.LegacyRadiusDips);
        Assert.Null(config.LegacyEdgeBlurDips);

        // Partial presence: explicit radiusUnits stays, absent edgeBlurUnits migrates from edgeBlurDips.
        const string partialExplicitJson = """
            {
              "version": 1,
              "radiusUnits": 5.0,
              "radiusDips": 340,
              "edgeBlurDips": 16
            }
            """;

        var partial = JsonSerializer.Deserialize<AppConfig>(partialExplicitJson, ConfigJsonOptions)!;
        partial.Normalize();

        Assert.Equal(AppConfig.DefaultRadiusUnits, partial.RadiusUnits);
        Assert.Equal(0.42, partial.EdgeBlurUnits);
        Assert.Null(partial.LegacyRadiusDips);
        Assert.Null(partial.LegacyEdgeBlurDips);
    }

    [Fact]
    public void RawDeserializedMonitorDiagonalInches_BeforeNormalize_SupportsCaseAndWhitespaceTrimmingWithoutDuplicates()
    {
        const string json = """
            {
              "version": 1,
              "monitorDiagonalInches": {
                "  \\\\.\\DISPLAY1  ": 32.0,
                "\\\\.\\display2": 24.5,
                "\\\\.\\DISPLAY2": 25.0
              }
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)!;

        // Before Normalize(), System.Text.Json uses the default Ordinal comparer.
        Assert.NotEqual(StringComparer.OrdinalIgnoreCase, config.MonitorDiagonalInches.Comparer);

        Assert.Equal(32.0, config.GetMonitorDiagonalInches(@"\\.\display1"));
        Assert.Equal(32.0, config.GetMonitorDiagonalInches(@"  \\.\display1  "));

        // Updating with different casing/no whitespace replaces the padded key without duplicates.
        config.SetMonitorDiagonalInches(@"\\.\display1", 34.126);
        Assert.Equal(34.13, config.GetMonitorDiagonalInches(@"\\.\DISPLAY1"));
        Assert.False(config.MonitorDiagonalInches.ContainsKey(@"  \\.\DISPLAY1  "));
        Assert.Single(config.MonitorDiagonalInches, p => string.Equals(p.Key.Trim(), @"\\.\DISPLAY1", StringComparison.OrdinalIgnoreCase));

        // Updating/clearing DISPLAY2 removes all case-variant keys from the Ordinal dictionary.
        config.SetMonitorDiagonalInches(@" \\.\Display2 ", 28.0);
        Assert.Equal(28.0, config.GetMonitorDiagonalInches(@"\\.\display2"));
        Assert.Single(config.MonitorDiagonalInches, p => string.Equals(p.Key.Trim(), @"\\.\DISPLAY2", StringComparison.OrdinalIgnoreCase));

        config.SetMonitorDiagonalInches(@"\\.\DISPLAY2", AppConfig.DefaultMonitorDiagonalInches);
        Assert.Equal(AppConfig.DefaultMonitorDiagonalInches, config.GetMonitorDiagonalInches(@"\\.\display2"));
        Assert.DoesNotContain(config.MonitorDiagonalInches.Keys, k => string.Equals(k.Trim(), @"\\.\DISPLAY2", StringComparison.OrdinalIgnoreCase));

        config.SetMonitorDiagonalInches(@"\\.\DISPLAY1", null);
        Assert.Empty(config.MonitorDiagonalInches);
    }

    [Theory]
    [InlineData("0", "0", AppConfig.DefaultRadiusUnits, 0.0)]
    [InlineData("-10", "-5", AppConfig.DefaultRadiusUnits, AppConfig.DefaultEdgeBlurUnits)]
    [InlineData("99999", "99999", AppConfig.MaxRadiusUnits, AppConfig.MaxEdgeBlurUnits)]
    [InlineData("1", "1", AppConfig.MinRadiusUnits, 0.03)]
    [InlineData("2", "1", AppConfig.MinRadiusUnits, 0.03)]
    public void LegacyRadiusAndEdgeBlurDips_InvalidOrExtremeValues_FallBackOrClamp(
        string radiusDipsToken,
        string edgeBlurDipsToken,
        double expectedRadiusUnits,
        double expectedEdgeBlurUnits)
    {
        var json = $$"""
            {
              "version": 1,
              "radiusDips": {{radiusDipsToken}},
              "edgeBlurDips": {{edgeBlurDipsToken}}
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)!;
        config.Normalize();

        Assert.Equal(expectedRadiusUnits, config.RadiusUnits);
        Assert.Equal(expectedEdgeBlurUnits, config.EdgeBlurUnits);
        Assert.Null(config.LegacyRadiusDips);
        Assert.Null(config.LegacyEdgeBlurDips);
    }

    [Fact]
    public void LegacyRadiusAndEdgeBlurDips_NonFiniteValues_FallBackToDefaults()
    {
        var config = new AppConfig
        {
            LegacyRadiusDips = double.NaN,
            LegacyEdgeBlurDips = double.PositiveInfinity,
        };

        config.Normalize();

        Assert.Equal(AppConfig.DefaultRadiusUnits, config.RadiusUnits);
        Assert.Equal(AppConfig.DefaultEdgeBlurUnits, config.EdgeBlurUnits);
        Assert.Null(config.LegacyRadiusDips);
        Assert.Null(config.LegacyEdgeBlurDips);
    }

    [Theory]
    [InlineData(1e-9, AppConfig.MinRadiusUnits)]
    [InlineData(0.0, AppConfig.DefaultRadiusUnits)]
    [InlineData(-10.0, AppConfig.DefaultRadiusUnits)]
    [InlineData(double.NaN, AppConfig.DefaultRadiusUnits)]
    public void ExplicitRadiusUnits_TinyPositiveClampsToMin_InvalidFallsBackToDefault(
        double rawRadiusUnits,
        double expectedRadiusUnits)
    {
        var config = new AppConfig
        {
            RadiusUnits = rawRadiusUnits,
        };

        config.Normalize();

        Assert.Equal(expectedRadiusUnits, config.RadiusUnits);
    }

    [Fact]
    public void ConfigEquals_And_MonitorDiagonalsEqual_HandleDefaultsCaseWhitespaceAndMetricChanges()
    {
        var empty = new AppConfig();
        var explicitDefaultDiagonal = new AppConfig
        {
            MonitorDiagonalInches = { [@"  \\.\display1  "] = AppConfig.DefaultMonitorDiagonalInches },
        };
        var nearDefaultRoundingToDefault = new AppConfig
        {
            MonitorDiagonalInches = { [@"\\.\DISPLAY1"] = 27.004 },
        };

        Assert.True(SettingsWindow.ConfigEquals(empty, explicitDefaultDiagonal));
        Assert.True(SettingsWindow.MonitorDiagonalsEqual(null, explicitDefaultDiagonal.MonitorDiagonalInches));
        Assert.True(SettingsWindow.ConfigEquals(empty, nearDefaultRoundingToDefault));
        Assert.True(SettingsWindow.MonitorDiagonalsEqual(null, nearDefaultRoundingToDefault.MonitorDiagonalInches));

        var with32A = new AppConfig
        {
            MonitorDiagonalInches = { [@"  \\.\display1  "] = 32.0 },
        };
        var with32B = new AppConfig
        {
            MonitorDiagonalInches = { [@"\\.\DISPLAY1"] = 32.0 },
        };
        Assert.True(SettingsWindow.ConfigEquals(with32A, with32B));
        Assert.False(SettingsWindow.ConfigEquals(empty, with32A));

        // Canonical diagonal rounding & clamping equivalence.
        var with49 = new AppConfig { MonitorDiagonalInches = { [@"\\.\DISPLAY1"] = 4.9 } };
        var with50 = new AppConfig { MonitorDiagonalInches = { [@"\\.\display1"] = 5.0 } };
        Assert.True(SettingsWindow.ConfigEquals(with49, with50));
        Assert.True(SettingsWindow.MonitorDiagonalsEqual(with49.MonitorDiagonalInches, with50.MonitorDiagonalInches));

        var with31546 = new AppConfig { MonitorDiagonalInches = { [@"\\.\DISPLAY1"] = 31.546 } };
        var with3155 = new AppConfig { MonitorDiagonalInches = { [@"\\.\display1"] = 31.55 } };
        Assert.True(SettingsWindow.ConfigEquals(with31546, with3155));
        Assert.True(SettingsWindow.MonitorDiagonalsEqual(with31546.MonitorDiagonalInches, with3155.MonitorDiagonalInches));

        var with24 = new AppConfig
        {
            MonitorDiagonalInches = { [@"\\.\DISPLAY1"] = 24.0 },
        };
        Assert.False(SettingsWindow.ConfigEquals(with32A, with24));

        // Assignments == null vs empty/null/whitespace entries compares equal without throwing.
        var withNullAssignments = new AppConfig { Assignments = null! };
        var withExplicitBlankAssignments = new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = null,
                [@"\\.\DISPLAY2"] = "   ",
                ["   "] = "Anby",
            },
        };
        Assert.True(SettingsWindow.ConfigEquals(empty, withNullAssignments));
        Assert.True(SettingsWindow.ConfigEquals(withNullAssignments, withExplicitBlankAssignments));
        Assert.True(SettingsWindow.ConfigEquals(empty, withExplicitBlankAssignments));

        var withTrimmedAssignmentA = new AppConfig
        {
            Assignments =
            {
                [@"  \\.\display1  "] = "  Anby  ",
                [@"\\.\DISPLAY2"] = null,
            },
        };
        var withTrimmedAssignmentB = new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = "Anby",
                [@"\\.\DISPLAY3"] = "   ",
            },
        };
        Assert.True(SettingsWindow.ConfigEquals(withTrimmedAssignmentA, withTrimmedAssignmentB));
        Assert.False(SettingsWindow.ConfigEquals(withNullAssignments, withTrimmedAssignmentA));

        var changedRadius = empty.Clone();
        changedRadius.RadiusUnits = 6.5;
        Assert.False(SettingsWindow.ConfigEquals(empty, changedRadius));

        var changedEdgeBlur = empty.Clone();
        changedEdgeBlur.EdgeBlurUnits = 0.8;
        Assert.False(SettingsWindow.ConfigEquals(empty, changedEdgeBlur));
    }

    [Fact]
    public void MonitorSizeUnits_AreLenientInJson_TrimKeys_AndDropInchDefaultsOnNormalize()
    {
        const string json = """
            {
              "monitorSizeUnits": {
                "  \\\\.\\DISPLAY1  ": "cm",
                "\\\\.\\DISPLAY2": "IN",
                "\\\\.\\DISPLAY3": 1,
                "\\\\.\\DISPLAY4": "bogus",
                "\\\\.\\DISPLAY5": 7,
                "\\\\.\\DISPLAY6": 1.0,
                "\\\\.\\DISPLAY7": "1.0"
              }
            }
            """;

        var config = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOptions)!;
        Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(@"\\.\display1"));
        Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(@"\\.\DISPLAY3"));
        Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(@"\\.\DISPLAY6"));
        Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(@"\\.\DISPLAY7"));

        config.Normalize();

        Assert.Equal(
            new Dictionary<string, SizeUnit>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\\.\DISPLAY1"] = SizeUnit.Centimeters,
                [@"\\.\DISPLAY3"] = SizeUnit.Centimeters,
                [@"\\.\DISPLAY6"] = SizeUnit.Centimeters,
                [@"\\.\DISPLAY7"] = SizeUnit.Centimeters,
            },
            config.MonitorSizeUnits);

        // Canonical names are written back, never the short aliases.
        var saved = JsonSerializer.Serialize(config, ConfigJsonOptions);
        Assert.Contains("\"Centimeters\"", saved);
        Assert.DoesNotContain("\"cm\"", saved);
        Assert.DoesNotContain("\"in\"", saved);
    }

    [Fact]
    public void MonitorSizeUnits_SetAndGet_RemoveInchDefaults_AndCloneDeepCopies()
    {
        var config = new AppConfig();
        Assert.Equal(AppConfig.DefaultMonitorSizeUnit, config.GetMonitorSizeUnit(null!));
        Assert.Equal(AppConfig.DefaultMonitorSizeUnit, config.GetMonitorSizeUnit("   "));
        Assert.Equal(AppConfig.DefaultMonitorSizeUnit, config.GetMonitorSizeUnit(@"\\.\DISPLAY1"));

        config.SetMonitorSizeUnit(null!, SizeUnit.Centimeters);
        config.SetMonitorSizeUnit("   ", SizeUnit.Centimeters);
        Assert.Empty(config.MonitorSizeUnits);

        config.SetMonitorSizeUnit(@"  \\.\DISPLAY1  ", SizeUnit.Centimeters);
        Assert.True(config.MonitorSizeUnits.TryGetValue(@"\\.\DISPLAY1", out var stored));
        Assert.Equal(SizeUnit.Centimeters, stored);
        Assert.DoesNotContain(@"  \\.\DISPLAY1  ", config.MonitorSizeUnits.Keys);
        Assert.Equal(SizeUnit.Centimeters, config.GetMonitorSizeUnit(@"\\.\display1"));

        var clone = config.Clone();
        Assert.Equal(SizeUnit.Centimeters, clone.GetMonitorSizeUnit(@"\\.\DISPLAY1"));
        config.SetMonitorSizeUnit(@"\\.\DISPLAY1", SizeUnit.Inches);
        Assert.Equal(SizeUnit.Centimeters, clone.GetMonitorSizeUnit(@"\\.\DISPLAY1"));

        // Canonical comparison: absent == explicit inches, cm is a change.
        var explicitInches = new AppConfig();
        explicitInches.SetMonitorSizeUnit(@"\\.\DISPLAY2", SizeUnit.Inches);
        Assert.True(SettingsWindow.ConfigEquals(new AppConfig(), explicitInches));
        Assert.False(SettingsWindow.ConfigEquals(new AppConfig(), clone));
        Assert.False(SettingsWindow.MonitorSizeUnitsEqual(null, clone.MonitorSizeUnits));
        Assert.True(SettingsWindow.MonitorSizeUnitsEqual(null, new Dictionary<string, SizeUnit>()));
    }

    [Fact]
    public void TryParseDiagonal_UsesActiveUnitUnlessSuffixWins_AndFormatsInCentimetres()
    {
        Assert.True(SettingsWindow.TryParseDiagonal("68.58", SizeUnit.Centimeters, false, out var fromCm));
        Assert.Equal(27.0, fromCm, 6);

        Assert.True(SettingsWindow.TryParseDiagonal("68,58", SizeUnit.Centimeters, true, out var commaCm));
        Assert.Equal(27.0, commaCm, 6);

        Assert.True(SettingsWindow.TryParseDiagonal("27", SizeUnit.Inches, false, out var inches));
        Assert.Equal(27.0, inches, 6);

        // An explicit suffix overrides the active display unit.
        Assert.True(SettingsWindow.TryParseDiagonal("27 in", SizeUnit.Centimeters, false, out var inchSuffix));
        Assert.Equal(27.0, inchSuffix, 6);
        Assert.True(SettingsWindow.TryParseDiagonal("27\"", SizeUnit.Centimeters, false, out var quoteSuffix));
        Assert.Equal(27.0, quoteSuffix, 6);
        Assert.True(SettingsWindow.TryParseDiagonal("27cm", SizeUnit.Inches, false, out var cmSuffix));
        Assert.Equal(27.0 / AppConfig.CmPerInch, cmSuffix, 6);

        Assert.False(SettingsWindow.TryParseDiagonal("abc", SizeUnit.Centimeters, false, out _));
        Assert.False(SettingsWindow.TryParseDiagonal("0", SizeUnit.Centimeters, false, out _));
        Assert.False(SettingsWindow.TryParseDiagonal("1e2", SizeUnit.Centimeters, false, out _));

        Assert.Equal("68.58", SettingsWindow.FormatDiagonal(27.0, SizeUnit.Centimeters));
        Assert.Equal("25.4", SettingsWindow.FormatDiagonal(10.0, SizeUnit.Centimeters));
        Assert.Equal("27", SettingsWindow.FormatDiagonal(27.0, SizeUnit.Inches));
    }

    [Theory]
    [InlineData("27", false, true, 27.0)]
    [InlineData("31.5", false, true, 31.5)]
    [InlineData("  24.5  ", false, true, 24.5)]
    [InlineData("27.", false, false, 0.0)]
    [InlineData("27.", true, true, 27.0)]
    [InlineData("31,", false, false, 0.0)]
    [InlineData("31,", true, true, 31.0)]
    [InlineData(".", true, false, 0.0)]
    [InlineData("27.,", false, false, 0.0)]
    [InlineData("27.,5", false, false, 0.0)]
    [InlineData("27.,5", true, false, 0.0)]
    [InlineData("27\"", false, true, 27.0)]
    [InlineData("27\u201D", false, true, 27.0)]
    [InlineData("27\u2033", false, true, 27.0)]
    [InlineData("27IN", false, true, 27.0)]
    [InlineData("31,5", false, true, 31.5)]
    [InlineData(" 24.5 in ", false, true, 24.5)]
    [InlineData("1e2", false, false, 0.0)]
    [InlineData("-5", false, false, 0.0)]
    [InlineData("0", false, false, 0.0)]
    [InlineData("-0", false, false, 0.0)]
    [InlineData("", false, false, 0.0)]
    [InlineData("   ", true, false, 0.0)]
    [InlineData(null, true, false, 0.0)]
    [InlineData("abc", false, false, 0.0)]
    [InlineData("NaN", true, false, 0.0)]
    [InlineData("Infinity", true, false, 0.0)]
    public void TryParseDiagonalInches_And_FormatDiagonalInches_MatchImplementation(
        string? rawText,
        bool allowTrailingDecimal,
        bool expectedSuccess,
        double expectedInches)
    {
        var parsed = SettingsWindow.TryParseDiagonalInches(rawText, allowTrailingDecimal, out var inches);

        Assert.Equal(expectedSuccess, parsed);
        Assert.Equal(expectedInches, inches, 6);
    }

    [Fact]
    public void FormatDiagonalInches_UsesInvariantCultureAndUpToTwoDecimals()
    {
        Assert.Equal("27", SettingsWindow.FormatDiagonalInches(27.0));
        Assert.Equal("31.5", SettingsWindow.FormatDiagonalInches(31.5));
        Assert.Equal("24.13", SettingsWindow.FormatDiagonalInches(24.126));
    }
}
