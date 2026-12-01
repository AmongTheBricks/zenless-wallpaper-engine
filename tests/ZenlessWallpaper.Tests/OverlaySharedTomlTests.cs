using ZenlessWallpaper.Models;
using ZenlessWallpaper.Overlay;
using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Tests;

public sealed class OverlaySharedTomlTests
{
    private static readonly SharedOverlaySettings Sample = new(
        NameFontSize: 120,
        FactionFontSize: 48,
        FontFamily: "Futura",
        LetterGap: -3.5,
        NameOffsetY: 12,
        FactionOffsetY: -8);

    [Fact]
    public void UpdateText_EmptyInput_WritesTemplateWithManagedKeys()
    {
        var text = OverlaySharedTomlCodec.UpdateText(null, Sample);

        Assert.Contains("# Shared text layout for every character wallpaper.", text);
        Assert.Contains("nameFontSize = 120", text);
        Assert.Contains("factionFontSize = 48", text);
        Assert.Contains("fontFamily = \"Futura\"", text);
        Assert.Contains("letterGap = -3.5", text);
        Assert.Contains("nameOffsetY = 12", text);
        Assert.Contains("factionOffsetY = -8", text);

        var document = OverlayTomlReader.ReadShared(text);
        Assert.Equal(120d, document.NameFontSize);
        Assert.Equal(-3.5d, document.LetterGap);
    }

    [Fact]
    public void UpdateText_PreservesCommentsUnknownKeysAndOrder()
    {
        const string existing = """
            # keep this comment
            scrollSpeed = 90

            nameFontSize = 10 # name size
            factionFontSize = 11
            fontFamily = "Old" # family
            letterGap = 1
            nameOffsetY = 2
            factionOffsetY = 3
            scrollGap = 700
            unknownKey = "keep me"

            [extra]
            nameFontSize = 5
            """;

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.Contains("# keep this comment", updated);
        Assert.Contains("scrollSpeed = 90", updated);
        Assert.Contains("scrollGap = 700", updated);
        Assert.Contains("unknownKey = \"keep me\"", updated);
        Assert.Contains("nameFontSize = 120 # name size", updated);
        Assert.Contains("fontFamily = \"Futura\" # family", updated);
        Assert.Contains("[extra]\nnameFontSize = 5", updated);
        Assert.True(
            updated.IndexOf("scrollSpeed", StringComparison.Ordinal)
            < updated.IndexOf("nameFontSize", StringComparison.Ordinal));
    }

    [Fact]
    public void UpdateText_DoesNotTreatHashInsideStringAsComment()
    {
        const string existing = "fontFamily = \"A#B\"\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.StartsWith("fontFamily = \"Futura\"\n", updated);
        Assert.Contains("nameFontSize = 120", updated);
    }

    [Fact]
    public void UpdateText_PreservesCrlfAndTrailingWhitespace()
    {
        const string existing = "nameFontSize = 10  \r\nfactionFontSize = 11\r\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.Contains("nameFontSize = 120  \r\n", updated);
        Assert.Contains("factionFontSize = 48\r\n", updated);
        Assert.DoesNotContain("\n", updated.Replace("\r\n", string.Empty));
    }

    [Fact]
    public void UpdateText_AppendsMissingKeysBeforeFirstTable()
    {
        const string existing = """
            # no managed keys yet
            scrollSpeed = 60

            [settings]
            mode = "a"
            """;

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        var headerIndex = updated.IndexOf("[settings]", StringComparison.Ordinal);
        Assert.True(headerIndex > 0);
        foreach (var key in new[]
                 {
                     "nameFontSize", "factionFontSize", "fontFamily",
                     "letterGap", "nameOffsetY", "factionOffsetY",
                 })
        {
            var keyIndex = updated.IndexOf(key + " =", StringComparison.Ordinal);
            Assert.True(keyIndex > 0, $"'{key}' was not appended.");
            Assert.True(keyIndex < headerIndex, $"'{key}' was appended after the table header.");
        }
    }

    [Fact]
    public void UpdateText_AppendsKeysAtEofWhenFileHasNoTrailingNewline()
    {
        const string existing = "scrollSpeed = 60";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.StartsWith("scrollSpeed = 60\nnameFontSize = 120\n", updated);
    }

    [Fact]
    public void UpdateText_EscapesQuotesAndBackslashes()
    {
        var settings = Sample with { FontFamily = "A\"B\\C" };

        var updated = OverlaySharedTomlCodec.UpdateText("fontFamily = \"Old\"\n", settings);

        Assert.Contains("fontFamily = \"A\\\"B\\\\C\"", updated);
        Assert.Equal("A\"B\\C", OverlayTomlReader.ReadShared(updated).FontFamily);
    }

    [Fact]
    public void UpdateText_DoesNotDuplicateManagedKeysInsideMultilineStrings()
    {
        const string existing =
            "notes = \"\"\"\n" +
            "nameFontSize = 10\n" +
            "\"\"\"\n" +
            "scrollSpeed = 60\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.Contains("nameFontSize = 10", updated);
        Assert.Contains("nameFontSize = 120", updated);
        Assert.Equal(2, CountOccurrences(updated, "nameFontSize"));
    }

    [Fact]
    public void UpdateText_RemovesDuplicateManagedKeys()
    {
        const string existing = "nameFontSize = 10\nnameFontSize = 20\nscrollSpeed = 60\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.Equal(1, CountOccurrences(updated, "nameFontSize"));
        Assert.Contains("nameFontSize = 120", updated);
        Assert.Contains("scrollSpeed = 60", updated);
        Assert.Equal(120d, OverlayTomlReader.ReadShared(updated).NameFontSize);
    }

    [Fact]
    public void UpdateText_ReplacesMultilineManagedStringWithSingleLine()
    {
        const string existing =
            "fontFamily = \"\"\"\n" +
            "Old Family\n" +
            "\"\"\"\n" +
            "scrollSpeed = 60\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.DoesNotContain("\"\"\"", updated);
        Assert.Contains("fontFamily = \"Futura\"", updated);
        Assert.Contains("scrollSpeed = 60", updated);
        Assert.Equal("Futura", OverlayTomlReader.ReadShared(updated).FontFamily);
    }

    [Fact]
    public void UpdateText_DoesNotTreatNestedArrayRowsAsTableHeaders()
    {
        const string existing =
            "matrix = [\n" +
            "  [1, 2],\n" +
            "]\n" +
            "nameFontSize = 10\n";

        var updated = OverlaySharedTomlCodec.UpdateText(existing, Sample);

        Assert.Contains("matrix = [\n  [1, 2],\n]", updated);
        Assert.Contains("nameFontSize = 120", updated);
        Assert.Equal(120d, OverlayTomlReader.ReadShared(updated).NameFontSize);
    }

    [Fact]
    public void Load_UnavailableAndMissing_DoNotCreateAnything()
    {
        using var temp = new TempDirectory();
        var service = new OverlaySharedTomlService();

        var unavailable = service.Load(
            System.IO.Path.Combine(temp.Path, "does-not-exist"));
        Assert.Equal(SharedOverlayLoadStatus.Unavailable, unavailable.Status);
        Assert.Equal(SharedOverlaySettings.Default, unavailable.Settings);

        var missing = service.Load(temp.Path);
        Assert.Equal(SharedOverlayLoadStatus.MissingFile, missing.Status);
        Assert.Equal(SharedOverlaySettings.Default, missing.Settings);
        Assert.NotNull(missing.FilePath);
        Assert.False(File.Exists(missing.FilePath));
    }

    [Fact]
    public void Load_ValidFile_ClampsAndFillsDefaults()
    {
        using var temp = new TempDirectory();
        TempDirectory.WriteFile(
            temp.Path,
            "overlay.shared.toml",
            """
            nameFontSize = 999999
            factionFontSize = 1
            fontFamily = "   "
            letterGap = -9999
            scrollSpeed = 90
            """);

        var result = new OverlaySharedTomlService().Load(temp.Path);

        Assert.Equal(SharedOverlayLoadStatus.Loaded, result.Status);
        Assert.Null(result.Warning);
        Assert.Equal(SharedOverlaySettings.MaxFontSize, result.Settings.NameFontSize);
        Assert.Equal(SharedOverlaySettings.MinFontSize, result.Settings.FactionFontSize);
        Assert.Equal(SharedOverlaySettings.DefaultFontFamily, result.Settings.FontFamily);
        Assert.Equal(SharedOverlaySettings.MinLetterGap, result.Settings.LetterGap);
        Assert.Equal(SharedOverlaySettings.DefaultOffsetY, result.Settings.NameOffsetY);
    }

    [Fact]
    public void Load_InvalidToml_ReturnsDefaultsWithWarning()
    {
        using var temp = new TempDirectory();
        TempDirectory.WriteFile(temp.Path, "overlay.shared.toml", "nameFontSize = [");

        var result = new OverlaySharedTomlService().Load(temp.Path);

        Assert.Equal(SharedOverlayLoadStatus.InvalidToml, result.Status);
        Assert.Equal(SharedOverlaySettings.Default, result.Settings);
        Assert.NotNull(result.Warning);
    }

    [Fact]
    public void Save_UpdatesFileAndKeepsUnknownKeys()
    {
        using var temp = new TempDirectory();
        TempDirectory.WriteFile(
            temp.Path,
            "overlay.shared.toml",
            "scrollSpeed = 60\nnote = \"keep\"\n");

        var result = new OverlaySharedTomlService().Save(temp.Path, Sample);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.FilePath);
        var text = File.ReadAllText(result.FilePath!);
        Assert.Contains("scrollSpeed = 60", text);
        Assert.Contains("note = \"keep\"", text);
        Assert.Contains("nameFontSize = 120", text);
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));

        var loaded = new OverlaySharedTomlService().Load(temp.Path);
        Assert.Equal(SharedOverlayLoadStatus.Loaded, loaded.Status);
        Assert.Equal(Sample, loaded.Settings);
    }

    [Fact]
    public void Save_CorruptFile_BacksUpAndRewritesFreshTemplate()
    {
        using var temp = new TempDirectory();
        TempDirectory.WriteFile(temp.Path, "overlay.shared.toml", "nameFontSize = [");

        var service = new OverlaySharedTomlService();
        var result = service.Save(temp.Path, Sample);

        Assert.True(result.Success, result.ErrorMessage);
        var backups = Directory.GetFiles(temp.Path, "overlay.shared.toml.corrupt-*.bak");
        Assert.Single(backups);
        Assert.Equal("nameFontSize = [", File.ReadAllText(backups[0]));

        var loaded = service.Load(temp.Path);
        Assert.Equal(SharedOverlayLoadStatus.Loaded, loaded.Status);
        Assert.Equal(Sample, loaded.Settings);
    }

    [Fact]
    public void Settings_Normalize_CoercesNonFiniteAndTrimsFamily()
    {
        var normalized = new SharedOverlaySettings(
            double.NaN,
            double.PositiveInfinity,
            "  Elephant  ",
            double.NegativeInfinity,
            2000,
            -2000).Normalize();

        Assert.Equal(SharedOverlaySettings.DefaultNameFontSize, normalized.NameFontSize);
        Assert.Equal(SharedOverlaySettings.DefaultFactionFontSize, normalized.FactionFontSize);
        Assert.Equal("Elephant", normalized.FontFamily);
        Assert.Equal(SharedOverlaySettings.DefaultLetterGap, normalized.LetterGap);
        Assert.Equal(SharedOverlaySettings.MaxOffsetY, normalized.NameOffsetY);
        Assert.Equal(SharedOverlaySettings.MinOffsetY, normalized.FactionOffsetY);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Settings_Normalize_NonFiniteNumericValues_FallBackToDefaults(double nonFinite)
    {
        var normalized = new SharedOverlaySettings(
            NameFontSize: nonFinite,
            FactionFontSize: nonFinite,
            FontFamily: "Futura",
            LetterGap: nonFinite,
            NameOffsetY: nonFinite,
            FactionOffsetY: nonFinite).Normalize();

        Assert.Equal(SharedOverlaySettings.DefaultNameFontSize, normalized.NameFontSize);
        Assert.Equal(SharedOverlaySettings.DefaultFactionFontSize, normalized.FactionFontSize);
        Assert.Equal(SharedOverlaySettings.DefaultLetterGap, normalized.LetterGap);
        Assert.Equal(SharedOverlaySettings.DefaultOffsetY, normalized.NameOffsetY);
        Assert.Equal(SharedOverlaySettings.DefaultOffsetY, normalized.FactionOffsetY);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \t\r\n")]
    [InlineData(null)]
    public void Settings_Normalize_BlankOrNullFontFamily_DefaultsToElephant(string? family)
    {
        var normalized = (SharedOverlaySettings.Default with { FontFamily = family! }).Normalize();

        Assert.Equal("Elephant", normalized.FontFamily);
        Assert.Equal(SharedOverlaySettings.DefaultFontFamily, normalized.FontFamily);
    }

    [Fact]
    public void Settings_Normalize_ClampsOutOfRangeValues_AndPreservesValidFractionals()
    {
        var low = new SharedOverlaySettings(
            NameFontSize: -10,
            FactionFontSize: 0,
            FontFamily: "  Custom Font  ",
            LetterGap: -5000,
            NameOffsetY: -5000,
            FactionOffsetY: -5000).Normalize();

        Assert.Equal(SharedOverlaySettings.MinFontSize, low.NameFontSize);
        Assert.Equal(SharedOverlaySettings.MinFontSize, low.FactionFontSize);
        Assert.Equal("Custom Font", low.FontFamily);
        Assert.Equal(SharedOverlaySettings.MinLetterGap, low.LetterGap);
        Assert.Equal(SharedOverlaySettings.MinOffsetY, low.NameOffsetY);
        Assert.Equal(SharedOverlaySettings.MinOffsetY, low.FactionOffsetY);

        var high = new SharedOverlaySettings(
            NameFontSize: 100000,
            FactionFontSize: 100000,
            FontFamily: "Futura",
            LetterGap: 500,
            NameOffsetY: 5000,
            FactionOffsetY: 5000).Normalize();

        Assert.Equal(SharedOverlaySettings.MaxFontSize, high.NameFontSize);
        Assert.Equal(SharedOverlaySettings.MaxFontSize, high.FactionFontSize);
        Assert.Equal(SharedOverlaySettings.MaxLetterGap, high.LetterGap);
        Assert.Equal(SharedOverlaySettings.MaxOffsetY, high.NameOffsetY);
        Assert.Equal(SharedOverlaySettings.MaxOffsetY, high.FactionOffsetY);

        var fractional = new SharedOverlaySettings(
            NameFontSize: 330.25,
            FactionFontSize: 52.75,
            FontFamily: "Segoe UI",
            LetterGap: -7.5,
            NameOffsetY: 14.125,
            FactionOffsetY: -9.375).Normalize();

        Assert.Equal(330.25, fractional.NameFontSize);
        Assert.Equal(52.75, fractional.FactionFontSize);
        Assert.Equal("Segoe UI", fractional.FontFamily);
        Assert.Equal(-7.5, fractional.LetterGap);
        Assert.Equal(14.125, fractional.NameOffsetY);
        Assert.Equal(-9.375, fractional.FactionOffsetY);
    }

    [Fact]
    public void CharacterOverlayConfig_TryLoad_WithSharedOverride_UsesOverrideWithoutReadingSharedFileFromDisk()
    {
        using var temp = new TempDirectory();
        // Malformed overlay.shared.toml on disk would fail parsing and emit a warning if read.
        TempDirectory.WriteFile(temp.Path, "overlay.shared.toml", "nameFontSize = [");
        var charDir = temp.CreateSubdirectory("Faction", "Miyabi");
        TempDirectory.WriteFile(charDir, "overlay.toml", "name = \"Miyabi\"\nfaction = \"Section 6\"\n");

        var sharedOverride = new CharacterOverlayConfig.SharedOverlayConfig(
            NameFontSize: 330,
            FactionFontSize: 52.5,
            FontFamily: "OverrideFont",
            LetterGap: -7.5,
            NameOffsetY: 22.5,
            FactionOffsetY: -14.25,
            ScrollSpeedRefPxPerSec: 125,
            ScrollGapRefPx: 850);

        var loaded = CharacterOverlayConfig.TryLoad(
            charDir,
            "Fallback",
            out var config,
            out var warning,
            sharedOverride: sharedOverride);

        Assert.True(loaded);
        Assert.Null(warning);
        Assert.Equal("MIYABI", config.Name);
        Assert.Equal("SECTION 6", config.Faction);
        Assert.Equal(330, config.NameFontSizeDips);
        Assert.Equal(52.5, config.FactionFontSizeDips);
        Assert.Equal("OverrideFont", config.FontFamily);
        Assert.Equal(-7.5, config.LetterGapDips);
        Assert.Equal(22.5, config.NameOffsetY);
        Assert.Equal(-14.25, config.FactionOffsetY);
        Assert.Equal(125, config.ScrollSpeedRefPxPerSec);
        Assert.Equal(850, config.ScrollGapRefPx);

        // Even when overlay.toml is absent, sharedOverride still populates defaults without reading disk.
        var emptyCharDir = temp.CreateSubdirectory("Faction", "NoSidecar");
        var loadedMissing = CharacterOverlayConfig.TryLoad(
            emptyCharDir,
            "NoSidecar",
            out var defaultConfig,
            out var missingWarning,
            sharedOverride: sharedOverride);

        Assert.False(loadedMissing);
        Assert.Null(missingWarning);
        Assert.Equal(330, defaultConfig.NameFontSizeDips);
        Assert.Equal(52.5, defaultConfig.FactionFontSizeDips);
        Assert.Equal("OverrideFont", defaultConfig.FontFamily);
        Assert.Equal(-7.5, defaultConfig.LetterGapDips);
        Assert.Equal(22.5, defaultConfig.NameOffsetY);
        Assert.Equal(-14.25, defaultConfig.FactionOffsetY);
        Assert.Equal(125, defaultConfig.ScrollSpeedRefPxPerSec);
        Assert.Equal(850, defaultConfig.ScrollGapRefPx);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
