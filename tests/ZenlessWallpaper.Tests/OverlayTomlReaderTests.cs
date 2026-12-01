using ZenlessWallpaper.Overlay;

namespace ZenlessWallpaper.Tests;

public sealed class OverlayTomlReaderTests
{
    [Theory]
    [InlineData("background-style = \"image\"", "image")]
    [InlineData("backgroundStyle = \"image\"", "image")]
    [InlineData("background-style = \"tint\"", "tint")]
    [InlineData("backgroundStyle = \"tint\"", "tint")]
    public void ReadOverlay_ParsesKebabAndCamelCaseBackgroundStyleIdentically(
        string tomlLine,
        string expected)
    {
        var doc = OverlayTomlReader.ReadOverlay(tomlLine);

        Assert.Equal(expected, doc.BackgroundStyle);
    }

    [Fact]
    public void ReadOverlay_PrefersKebabCaseBackgroundStyle_WhenBothKeysArePresent()
    {
        const string toml = """
            background-style = "image"
            backgroundStyle = "tint"
            """;

        var doc = OverlayTomlReader.ReadOverlay(toml);

        Assert.Equal("image", doc.BackgroundStyle);
    }

    [Fact]
    public void ReadOverlay_MissingUnknownAndWhitespaceValues_AreHandledCleanly()
    {
        var emptyDoc = OverlayTomlReader.ReadOverlay("   \r\n\t  ");
        Assert.Null(emptyDoc.BackgroundStyle);
        Assert.Null(emptyDoc.Name);
        Assert.Null(emptyDoc.Enabled);

        const string tomlWithUnknowns = """
            name = "Miyabi"
            unknown-key = "ignored"
            [extra_table]
            nested = 42
            """;

        var parsed = OverlayTomlReader.ReadOverlay(tomlWithUnknowns);
        Assert.Equal("Miyabi", parsed.Name);
        Assert.Null(parsed.BackgroundStyle);
        Assert.Null(parsed.Faction);
    }

    [Fact]
    public void ReadOverlay_NonStringBackgroundStyle_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() =>
            OverlayTomlReader.ReadOverlay("backgroundStyle = 42"));
    }

    [Theory]
    [InlineData("background-style = \"image\"", 4)]
    [InlineData("backgroundStyle = \"image\"", 4)]
    [InlineData("background-style = \"tint\"", 0)]
    [InlineData("backgroundStyle = \"tint\"", 0)]
    [InlineData("backgroundStyle = \"unknown-mode\"", 0)]
    [InlineData("", 0)]
    public void CharacterOverlayConfig_TryLoad_ResolvesBackgroundModeFromBothStyleKeys(
        string styleLine,
        int expectedMode)
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Section 6", "Miyabi");
        TempDirectory.WriteFile(
            charDir,
            "overlay.toml",
            $"""
            name = "Miyabi"
            {styleLine}
            """);

        var loaded = CharacterOverlayConfig.TryLoad(charDir, "Miyabi", out var config, out var warning);

        Assert.True(loaded);
        Assert.Null(warning);
        Assert.Equal(expectedMode, config.BackgroundMode);
    }

    [Fact]
    public void CharacterOverlayConfig_TryLoad_UnknownBackgroundStyleWithGradient_FallsBackToGradientMode()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Faction", "Agent");
        TempDirectory.WriteFile(
            charDir,
            "overlay.toml",
            """
            name = "Agent"
            backgroundStyle = "mystery-style"
            gradient-top = "#112233"
            gradient-bottom = "#445566"
            """);

        var loaded = CharacterOverlayConfig.TryLoad(charDir, "Agent", out var config, out var warning);

        Assert.True(loaded);
        Assert.Null(warning);
        Assert.Equal(1, config.BackgroundMode);
        Assert.Equal(0xFF112233u, config.GradientTopArgb);
        Assert.Equal(0xFF445566u, config.GradientBottomArgb);
    }
}
