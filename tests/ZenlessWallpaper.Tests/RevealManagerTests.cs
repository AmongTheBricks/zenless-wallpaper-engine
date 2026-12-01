using ZenlessWallpaper.Graphics;
using ZenlessWallpaper.Models;
using ZenlessWallpaper.Rendering;
using ZenlessWallpaper.Reveal;
using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Tests;

public sealed class RevealManagerTests
{
    private static MonitorInfo CreateMonitor(
        string deviceName = @"\\.\DISPLAY1",
        int left = 0,
        int top = 0,
        int width = 1920,
        int height = 1080,
        bool isPrimary = true,
        uint dpi = 96,
        uint refreshHz = 60,
        long adapterLuid = 0)
    {
        return new MonitorInfo
        {
            DeviceName = deviceName,
            Bounds = new PixelRect(left, top, width, height),
            WorkArea = new PixelRect(left, top, width, height),
            DpiX = dpi,
            DpiY = dpi,
            IsPrimary = isPrimary,
            AdapterLuid = adapterLuid,
            RefreshHz = refreshHz,
        };
    }

    private static CharacterEntry CreateCharacter(
        string name = "Anby",
        string? basePath = @"C:\lib\Anby\image-c0.png",
        string? revealPath = @"C:\lib\Anby\image-c3.png",
        string? c6Path = @"C:\lib\Anby\image-c6.png",
        string folderPath = @"C:\lib\Anby",
        string faction = "Cunning Hares")
    {
        return new CharacterEntry(
            name,
            basePath,
            revealPath,
            folderPath,
            name,
            faction,
            basePath is not null || revealPath is not null || c6Path is not null)
        {
            HasBaseImage = basePath is not null,
            HasRevealImage = revealPath is not null,
            HasC6Image = c6Path is not null,
            C6ImagePath = c6Path,
        };
    }

    private static WorkerWDiscovery InfeasibleDiscovery() =>
        new(
            Progman: IntPtr.Zero,
            DefViewHost: IntPtr.Zero,
            DefViewChild: IntPtr.Zero,
            WorkerW: IntPtr.Zero,
            WorkerWRect: null,
            WorkerWCandidates: 0,
            HostingFeasible: false,
            Source: "none",
            Notes: "simulated infeasible desktop hosting");

    [Fact]
    public void CountExpectedOverlays_CountsOnlyAssignedMonitorsWithLoadedCharacters()
    {
        var monitors = new[]
        {
            CreateMonitor(@"\\.\DISPLAY1", isPrimary: true),
            CreateMonitor(@"\\.\DISPLAY2", left: 1920, isPrimary: false),
            CreateMonitor(@"\\.\DISPLAY3", left: 3840, isPrimary: false),
            CreateMonitor(@"\\.\DISPLAY4", left: 5760, isPrimary: false),
        };
        var characters = new[]
        {
            CreateCharacter("Anby"),
            CreateCharacter("Nicole"),
        };
        var config = new AppConfig
        {
            Assignments = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\\.\display1"] = "anby",      // valid (case-insensitive)
                [@"\\.\DISPLAY2"] = null,        // unassigned
                [@"\\.\DISPLAY3"] = "Missing",   // character not in library
                [@"\\.\DISPLAY4"] = "   ",       // blank assignment
                [@"\\.\DISPLAY9"] = "Nicole",    // disconnected monitor
            },
        };

        Assert.Equal(1, RevealManager.CountExpectedOverlays(config, characters, monitors));
        Assert.Equal(0, RevealManager.CountExpectedOverlays(config, Array.Empty<CharacterEntry>(), monitors));
        Assert.Equal(0, RevealManager.CountExpectedOverlays(config, characters, Array.Empty<MonitorInfo>()));

        Assert.Equal(2, RevealManager.CountNonBlankAssignments(config, monitors));
        Assert.Equal(0, RevealManager.CountNonBlankAssignments(config, Array.Empty<MonitorInfo>()));
        Assert.True(RevealManager.HasNonBlankAssignment(config));
        Assert.False(RevealManager.HasNonBlankAssignment(new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = null,
                [@"\\.\DISPLAY2"] = "   ",
            },
        }));
    }

    [Fact]
    public void Apply_And_ApplyAsync_WithUnresolvedAssignment_ReturnsFailureNonDestructively()
    {
        var discoveryCalled = false;
        using var manager = new RevealManager(() =>
        {
            discoveryCalled = true;
            return InfeasibleDiscovery();
        });

        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };
        var missingCharConfig = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "NonExistentCharacter" },
        };

        var syncMissing = manager.Apply(missingCharConfig, characters, monitors);
        Assert.False(discoveryCalled);
        Assert.False(syncMissing.Success);
        Assert.False(syncMissing.Cancelled);
        Assert.Equal(0, syncMissing.BuiltCount);
        Assert.Equal(0, syncMissing.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(syncMissing.ErrorMessage));

        var syncEmptyLibrary = manager.Apply(
            new AppConfig { Assignments = { [@"\\.\DISPLAY1"] = "Anby" } },
            Array.Empty<CharacterEntry>(),
            monitors);
        Assert.False(discoveryCalled);
        Assert.False(syncEmptyLibrary.Success);
        Assert.False(syncEmptyLibrary.Cancelled);
        Assert.Equal(0, syncEmptyLibrary.BuiltCount);
        Assert.Equal(0, syncEmptyLibrary.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(syncEmptyLibrary.ErrorMessage));

        var syncEmptyMonitors = manager.Apply(
            new AppConfig { Assignments = { [@"\\.\DISPLAY1"] = "Anby" } },
            characters,
            Array.Empty<MonitorInfo>());
        Assert.False(discoveryCalled);
        Assert.False(syncEmptyMonitors.Success);
        Assert.False(syncEmptyMonitors.Cancelled);
        Assert.Equal(0, syncEmptyMonitors.BuiltCount);
        Assert.Equal(0, syncEmptyMonitors.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(syncEmptyMonitors.ErrorMessage));
    }

    [Fact]
    public async Task ApplyAsync_WithUnresolvedAssignmentOrEmptyMonitors_ReturnsFailureNonDestructively()
    {
        var discoveryCalled = false;
        using var manager = new RevealManager(() =>
        {
            discoveryCalled = true;
            return InfeasibleDiscovery();
        });

        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };

        var missingCharResult = await manager.ApplyAsync(
            new AppConfig { Assignments = { [@"\\.\DISPLAY1"] = "DoesNotExist" } },
            characters,
            monitors,
            generation: 1,
            CancellationToken.None);

        Assert.False(discoveryCalled);
        Assert.False(missingCharResult.Success);
        Assert.False(missingCharResult.Cancelled);
        Assert.Equal(0, missingCharResult.BuiltCount);
        Assert.Equal(0, missingCharResult.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(missingCharResult.ErrorMessage));

        var emptyMonitorsResult = await manager.ApplyAsync(
            new AppConfig { Assignments = { [@"\\.\DISPLAY1"] = "Anby" } },
            characters,
            Array.Empty<MonitorInfo>(),
            generation: 2,
            CancellationToken.None);

        Assert.False(discoveryCalled);
        Assert.False(emptyMonitorsResult.Success);
        Assert.False(emptyMonitorsResult.Cancelled);
        Assert.Equal(0, emptyMonitorsResult.BuiltCount);
        Assert.Equal(0, emptyMonitorsResult.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(emptyMonitorsResult.ErrorMessage));
    }

    [Fact]
    public void Apply_WithPartialAssignmentResolution_ReportsOnlyResolvedExpectedCount()
    {
        using var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[]
        {
            CreateMonitor(@"\\.\DISPLAY1", isPrimary: true),
            CreateMonitor(@"\\.\DISPLAY2", left: 1920, isPrimary: false),
        };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = "Anby",
                [@"\\.\DISPLAY2"] = "MissingCharacter",
            },
        };

        Assert.Equal(2, RevealManager.CountNonBlankAssignments(config, monitors));
        Assert.Equal(1, RevealManager.CountExpectedOverlays(config, characters, monitors));
        Assert.True(manager.NeedsRecovery(config, characters, monitors));

        var result = manager.Apply(config, characters, monitors);
        Assert.False(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(1, result.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void NeedsRecovery_ReturnsFalse_WhenUnassignedOrAssignedToMissingCharacter()
    {
        using var manager = new RevealManager(InfeasibleDiscovery);
        var monitor = CreateMonitor(@"\\.\DISPLAY1");
        var characters = new[] { CreateCharacter("Anby") };

        var emptyConfig = new AppConfig();
        Assert.False(manager.NeedsRecovery(emptyConfig, characters, new[] { monitor }));

        var nullAssignment = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = null },
        };
        Assert.False(manager.NeedsRecovery(nullAssignment, characters, new[] { monitor }));

        var missingCharacter = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "DoesNotExist" },
        };
        Assert.False(manager.NeedsRecovery(missingCharacter, characters, new[] { monitor }));

        var validAssignmentEmptyLibrary = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
        };
        Assert.False(manager.NeedsRecovery(validAssignmentEmptyLibrary, Array.Empty<CharacterEntry>(), new[] { monitor }));
    }

    [Fact]
    public void NeedsRecovery_ReturnsTrue_WhenAssignedValidCharacterLacksLiveOverlay_AndFalseAfterDispose()
    {
        var manager = new RevealManager(InfeasibleDiscovery);
        var monitor = CreateMonitor(@"\\.\DISPLAY1");
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"\\.\display1"] = "ANBY",
            },
        };

        Assert.True(manager.NeedsRecovery(config, characters, new[] { monitor }));

        manager.Dispose();
        Assert.False(manager.NeedsRecovery(config, characters, new[] { monitor }));
    }

    [Fact]
    public void Apply_ClearingAllAssignments_ReturnsSuccessWithZeroBuiltAndZeroExpected()
    {
        var discoveryCalled = false;
        using var manager = new RevealManager(() =>
        {
            discoveryCalled = true;
            return InfeasibleDiscovery();
        });

        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = null },
        };

        var result = manager.Apply(config, characters, monitors);

        Assert.False(discoveryCalled);
        Assert.True(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(0, result.ExpectedCount);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void Apply_WithValidAssignment_WhenHostingInfeasible_ReturnsFailureWithErrorMessage()
    {
        using var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[]
        {
            CreateMonitor(@"\\.\DISPLAY1"),
            CreateMonitor(@"\\.\DISPLAY2", left: 1920, isPrimary: false),
        };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = "Anby",
                [@"\\.\DISPLAY2"] = "Anby",
            },
        };

        var result = manager.Apply(config, characters, monitors);

        Assert.False(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(2, result.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Apply_WithValidAssignment_WhenDiscoveryThrows_ReturnsFailureWithExceptionMessage()
    {
        using var manager = new RevealManager(() => throw new InvalidOperationException("explorer unavailable"));
        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
        };

        var result = manager.Apply(config, characters, monitors);

        Assert.False(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(1, result.ExpectedCount);
        Assert.Contains("explorer unavailable", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApplyAsync_ClearingAllAssignments_ReturnsSuccessWithZeroCounts()
    {
        using var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig();

        var result = await manager.ApplyAsync(config, characters, monitors, generation: 1, CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(0, result.ExpectedCount);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task ApplyAsync_WithSidecarOnlyCharacter_WhenHostingInfeasible_ReturnsFailureResult()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Faction", "SidecarOnly");
        TempDirectory.WriteFile(charDir, "overlay.toml", "name = \"SidecarOnly\"\n");

        using var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[]
        {
            CreateCharacter(
                name: "SidecarOnly",
                basePath: null,
                revealPath: null,
                c6Path: null,
                folderPath: charDir),
        };
        var config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "SidecarOnly" },
        };

        var result = await manager.ApplyAsync(config, characters, monitors, generation: 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.BuiltCount);
        Assert.Equal(1, result.ExpectedCount);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task ApplyAsync_WhenCancelledOrDisposed_ReportsCancelledAndNotSuccess()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Faction", "SidecarOnly");
        TempDirectory.WriteFile(charDir, "overlay.toml", "name = \"SidecarOnly\"\n");

        var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[]
        {
            CreateCharacter(
                name: "SidecarOnly",
                basePath: null,
                revealPath: null,
                c6Path: null,
                folderPath: charDir),
        };
        var config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "SidecarOnly" },
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelledResult = await manager.ApplyAsync(config, characters, monitors, generation: 1, cts.Token);
        Assert.True(cancelledResult.Cancelled);
        Assert.False(cancelledResult.Success);

        manager.Dispose();
        var disposedResult = await manager.ApplyAsync(config, characters, monitors, generation: 2, CancellationToken.None);
        Assert.True(disposedResult.Cancelled);
        Assert.False(disposedResult.Success);
    }

    [Fact]
    public void SameCharacter_DetectsC6ImagePathChanges_AndIgnoresCase()
    {
        var baseline = CreateCharacter();
        var sameCaseDifferent = baseline with
        {
            Name = "ANBY",
            BaseImagePath = @"c:\lib\anby\IMAGE-C0.PNG",
            RevealImagePath = @"c:\lib\anby\IMAGE-C3.PNG",
            C6ImagePath = @"c:\lib\anby\IMAGE-C6.PNG",
            FolderPath = @"c:\lib\anby",
        };
        var changedC6 = baseline with { C6ImagePath = @"C:\lib\Anby2\image-c6.png" };
        var removedC6 = baseline with { C6ImagePath = null };
        var changedBase = baseline with { BaseImagePath = @"C:\lib\Anby2\image-c0.png" };
        var changedReveal = baseline with { RevealImagePath = @"C:\lib\Anby2\image-c3.png" };

        Assert.True(RevealManager.SameCharacter(baseline, sameCaseDifferent));
        Assert.False(RevealManager.SameCharacter(baseline, changedC6));
        Assert.False(RevealManager.SameCharacter(baseline, removedC6));
        Assert.False(RevealManager.SameCharacter(removedC6, baseline));
        Assert.False(RevealManager.SameCharacter(baseline, changedBase));
        Assert.False(RevealManager.SameCharacter(baseline, changedReveal));
    }

    [Fact]
    public void ResolveAssetPaths_IncludesC6PathOnlyWhenEnabledAndExisting()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Faction", "Anby");
        var basePath = TempDirectory.WriteBytes(charDir, "image-c0.png", 4);
        var revealPath = TempDirectory.WriteBytes(charDir, "image-c3.png", 4);
        var c6Path = TempDirectory.WriteBytes(charDir, "image-c6.png", 4);

        var entry = CreateCharacter(
            name: "Anby",
            basePath: basePath,
            revealPath: revealPath,
            c6Path: c6Path,
            folderPath: charDir);

        var withoutC6 = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                entry,
                FrontLayer: LayerVariant.C0,
                BackLayer: LayerVariant.C3));
        Assert.Equal(
            new[]
            {
                ImageDecoder.NormalizePath(basePath),
                ImageDecoder.NormalizePath(revealPath),
            },
            withoutC6);

        var withC6 = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                entry,
                FrontLayer: LayerVariant.C3,
                BackLayer: LayerVariant.C6));
        Assert.Equal(
            new[]
            {
                ImageDecoder.NormalizePath(basePath),
                ImageDecoder.NormalizePath(revealPath),
                ImageDecoder.NormalizePath(c6Path),
            },
            withC6);

        File.Delete(c6Path);
        var withMissingC6 = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                entry,
                FrontLayer: LayerVariant.C3,
                BackLayer: LayerVariant.C6));
        Assert.DoesNotContain(ImageDecoder.NormalizePath(c6Path), withMissingC6, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(LayerVariant.C0, LayerVariant.C3, true, true, false, false, false, false)]
    [InlineData(LayerVariant.C3, LayerVariant.C6, true, true, true, true, false, false)]
    [InlineData(LayerVariant.C3, LayerVariant.C6, true, false, true, true, false, false)]
    [InlineData(LayerVariant.C0, LayerVariant.C6, true, true, true, true, true, true)]
    [InlineData(LayerVariant.C6, LayerVariant.C0, true, true, true, true, true, true)]
    [InlineData(LayerVariant.C6, LayerVariant.C6, false, false, true, true, false, false)]
    [InlineData(LayerVariant.C3, LayerVariant.C3, false, true, false, false, false, false)]
    [InlineData(LayerVariant.C3, LayerVariant.C0, true, true, false, false, false, false)]
    [InlineData(LayerVariant.C3, LayerVariant.C0, true, true, false, false, true, true)]
    public void ResolveAssetPaths_HandlesAllFrontBackLayerCombinations(
        LayerVariant frontLayer,
        LayerVariant backLayer,
        bool hasC0,
        bool hasC3,
        bool expectC6,
        bool expectMindscape,
        bool useImageBackgroundStyle,
        bool expectBackgroundPng)
    {
        using var temp = new TempDirectory();
        var bgDir = temp.CreateSubdirectory("backgrounds");
        var mindscapePath = TempDirectory.WriteBytes(bgDir, "mindscape_v1.png", 4);
        var charDir = temp.CreateSubdirectory("Faction", "Anby");
        var c0Path = hasC0 ? TempDirectory.WriteBytes(charDir, "image-c0.png", 4) : null;
        var c3Path = hasC3 ? TempDirectory.WriteBytes(charDir, "image-c3.png", 4) : null;
        var c6Path = TempDirectory.WriteBytes(charDir, "image-c6.png", 4);
        var backgroundPath = TempDirectory.WriteBytes(charDir, "background.png", 4);

        if (useImageBackgroundStyle)
        {
            TempDirectory.WriteFile(
                charDir,
                "overlay.toml",
                """
                name = "Anby"
                background-style = "image"
                """);
        }

        var entry = CreateCharacter(
            name: "Anby",
            basePath: c0Path,
            revealPath: c3Path,
            c6Path: c6Path,
            folderPath: charDir);

        var resolved = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(entry, frontLayer, backLayer));

        var expected = new List<string>();
        if (c0Path is not null)
        {
            expected.Add(ImageDecoder.NormalizePath(c0Path));
        }

        if (c3Path is not null)
        {
            expected.Add(ImageDecoder.NormalizePath(c3Path));
        }

        if (expectC6)
        {
            expected.Add(ImageDecoder.NormalizePath(c6Path));
        }

        if (expectMindscape)
        {
            expected.Add(ImageDecoder.NormalizePath(mindscapePath));
        }

        if (expectBackgroundPng)
        {
            expected.Add(ImageDecoder.NormalizePath(backgroundPath));
        }

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void ResolveAssetPaths_WhenMindscapeMissingInC0C6WithImageStyle_IncludesBackgroundFallback()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Faction", "Miyabi");
        var c0Path = TempDirectory.WriteBytes(charDir, "image-c0.png", 4);
        var c3Path = TempDirectory.WriteBytes(charDir, "image-c3.png", 4);
        var c6Path = TempDirectory.WriteBytes(charDir, "image-c6.png", 4);
        var backgroundPath = TempDirectory.WriteBytes(charDir, "background.png", 4);
        TempDirectory.WriteFile(
            charDir,
            "overlay.toml",
            """
            name = "Miyabi"
            background-style = "image"
            """);

        var entry = CreateCharacter(
            name: "Miyabi",
            basePath: c0Path,
            revealPath: c3Path,
            c6Path: c6Path,
            folderPath: charDir);

        var resolved = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                entry,
                FrontLayer: LayerVariant.C0,
                BackLayer: LayerVariant.C6));

        Assert.Equal(
            new[]
            {
                ImageDecoder.NormalizePath(c0Path),
                ImageDecoder.NormalizePath(c3Path),
                ImageDecoder.NormalizePath(c6Path),
                ImageDecoder.NormalizePath(backgroundPath),
            },
            resolved);
    }

    [Fact]
    public void ResolveAssetPaths_WhenC0AndC3MissingWithDefaultLayers_FallsBackToC6()
    {
        using var temp = new TempDirectory();
        var bgDir = temp.CreateSubdirectory("backgrounds");
        TempDirectory.WriteBytes(bgDir, "mindscape_v1.png", 4);
        var charDir = temp.CreateSubdirectory("Faction", "C6Only");
        var c6Path = TempDirectory.WriteBytes(charDir, "image-c6.png", 4);

        // Both null paths and non-existent paths should trigger C6 fallback.
        var nullBaseAndReveal = CreateCharacter(
            name: "C6Only",
            basePath: null,
            revealPath: null,
            c6Path: c6Path,
            folderPath: charDir);
        var resolvedNull = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                nullBaseAndReveal,
                FrontLayer: LayerVariant.C0,
                BackLayer: LayerVariant.C3));
        Assert.Equal(new[] { ImageDecoder.NormalizePath(c6Path) }, resolvedNull);

        var missingFiles = CreateCharacter(
            name: "C6Only",
            basePath: Path.Combine(charDir, "missing-c0.png"),
            revealPath: Path.Combine(charDir, "missing-c3.png"),
            c6Path: c6Path,
            folderPath: charDir);
        var resolvedMissingFiles = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(
                missingFiles,
                FrontLayer: LayerVariant.C0,
                BackLayer: LayerVariant.C3));
        Assert.Contains(ImageDecoder.NormalizePath(c6Path), resolvedMissingFiles, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlanChanges_PropagatesFrontAndBackLayersFromAppConfig()
    {
        using var temp = new TempDirectory();
        var bgDir = temp.CreateSubdirectory("backgrounds");
        var mindscapePath = TempDirectory.WriteBytes(bgDir, "mindscape_v1.png", 4);
        var anbyDir = temp.CreateSubdirectory("Cunning Hares", "Anby");
        var anbyC0 = TempDirectory.WriteBytes(anbyDir, "image-c0.png", 4);
        var anbyC3 = TempDirectory.WriteBytes(anbyDir, "image-c3.png", 4);
        var anbyC6 = TempDirectory.WriteBytes(anbyDir, "image-c6.png", 4);

        var anby = CreateCharacter("Anby", anbyC0, anbyC3, anbyC6, anbyDir);
        var monitors = new[]
        {
            CreateMonitor(@"\\.\DISPLAY1", isPrimary: true),
            CreateMonitor(@"\\.\DISPLAY2", left: 1920, isPrimary: false),
        };

        var config = new AppConfig
        {
            Assignments =
            {
                [@"\\.\DISPLAY1"] = "Anby",
                [@"\\.\DISPLAY2"] = "Anby",
            },
            FrontLayers =
            {
                [@"\\.\DISPLAY2"] = LayerVariant.C6,
            },
            BackLayers =
            {
                [@"\\.\DISPLAY2"] = LayerVariant.C0,
            },
        };

        using var manager = new RevealManager(InfeasibleDiscovery);
        var plan = manager.PlanChanges(config, new[] { anby }, monitors);

        Assert.True(plan.HasChanges);
        Assert.Equal(2, plan.Changes.Count);

        Assert.True(plan.TryGetChange(@"\\.\DISPLAY1", out var display1Plan));
        Assert.Equal(LayerVariant.C0, display1Plan.FrontLayer);
        Assert.Equal(LayerVariant.C3, display1Plan.BackLayer);
        Assert.DoesNotContain(ImageDecoder.NormalizePath(anbyC6), display1Plan.ImagePaths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(ImageDecoder.NormalizePath(mindscapePath), display1Plan.ImagePaths, StringComparer.OrdinalIgnoreCase);

        Assert.True(plan.TryGetChange(@"\\.\DISPLAY2", out var display2Plan));
        Assert.Equal(LayerVariant.C6, display2Plan.FrontLayer);
        Assert.Equal(LayerVariant.C0, display2Plan.BackLayer);
        Assert.Contains(ImageDecoder.NormalizePath(anbyC6), display2Plan.ImagePaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ImageDecoder.NormalizePath(mindscapePath), display2Plan.ImagePaths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void IsCharacterStateUnchanged_DetectsFrontOrBackLayerChanges()
    {
        var monitor = CreateMonitor(@"\\.\DISPLAY1");
        var character = CreateCharacter("Anby");
        var sameCharacterDifferentCase = character with
        {
            Name = "ANBY",
            BaseImagePath = @"c:\lib\anby\IMAGE-C0.PNG",
            RevealImagePath = @"c:\lib\anby\IMAGE-C3.PNG",
            C6ImagePath = @"c:\lib\anby\IMAGE-C6.PNG",
            FolderPath = @"c:\lib\anby",
        };

        using var overlay = new DCompRevealOverlay();
        var previous = new RevealManager.MonitorOverlay(monitor, character, overlay)
        {
            FrontLayer = LayerVariant.C0,
            BackLayer = LayerVariant.C3,
        };

        Assert.True(RevealManager.IsCharacterStateUnchanged(
            previous,
            sameCharacterDifferentCase,
            LayerVariant.C0,
            LayerVariant.C3));

        Assert.False(RevealManager.IsCharacterStateUnchanged(
            previous,
            character,
            LayerVariant.C3,
            LayerVariant.C3));

        Assert.False(RevealManager.IsCharacterStateUnchanged(
            previous,
            character,
            LayerVariant.C0,
            LayerVariant.C6));

        Assert.False(RevealManager.IsCharacterStateUnchanged(
            previous,
            character,
            LayerVariant.C6,
            LayerVariant.C0));
    }

    [Fact]
    public void GeometryAndRefreshHelpers_HandleBoundariesAndClamping()
    {
        var leftMonitor = CreateMonitor(@"\\.\DISPLAY1", left: 0, top: 0, width: 1920, height: 1080, isPrimary: true, dpi: 120, refreshHz: 60);
        var rightMonitor = CreateMonitor(@"\\.\DISPLAY2", left: 1920, top: 0, width: 2560, height: 1440, isPrimary: false, dpi: 96, refreshHz: 144);

        // True physical density: diagonal pixels / physical diagonal length.
        Assert.Equal(32.12, RevealManager.ResolvePixelsPerUnit(leftMonitor, 27.0), 2);
        Assert.Equal(42.83, RevealManager.ResolvePixelsPerUnit(rightMonitor, 27.0), 2);
        Assert.Equal(AppConfig.DipsPerCm, RevealManager.ResolvePixelsPerUnit(null, 27.0), 6);
        Assert.Equal(32.12, RevealManager.ResolvePixelsPerUnit(leftMonitor, double.NaN), 2);

        // Circle centered exactly on the seam x=1920 intersects both monitors.
        Assert.True(RevealManager.CircleIntersectsMonitor(1920, 500, leftMonitor, 200f, 16f));
        Assert.True(RevealManager.CircleIntersectsMonitor(1920, 500, rightMonitor, 200f, 16f));
        // Circle far to the left does not intersect right monitor.
        Assert.False(RevealManager.CircleIntersectsMonitor(100, 500, rightMonitor, 200f, 16f));

        // Highest refresh rate among intersecting monitors wins, clamped to [24, 240].
        var monitors = new[] { leftMonitor, rightMonitor };
        Assert.Equal(144, RevealManager.ResolveRefreshHz(monitors, new[] { true, true }, 60));
        Assert.Equal(60, RevealManager.ResolveRefreshHz(monitors, new[] { true, false }, 144));
        Assert.Equal(144, RevealManager.ResolveRefreshHz(monitors, new[] { false, false }, 144));
    }

    [Fact]
    public void PlanChanges_WithLiveOverlayDescriptor_OmitsAlreadyUploadedAssetsOnLayerSwitch()
    {
        using var temp = new TempDirectory();
        var bgDir = temp.CreateSubdirectory("backgrounds");
        var mindscapePath = TempDirectory.WriteBytes(bgDir, "mindscape_v1.png", 4);

        var anbyDir = temp.CreateSubdirectory("Cunning Hares", "Anby");
        var anbyC0 = TempDirectory.WriteBytes(anbyDir, "image-c0.png", 4);
        var anbyC3 = TempDirectory.WriteBytes(anbyDir, "image-c3.png", 4);
        var anbyC6 = TempDirectory.WriteBytes(anbyDir, "image-c6.png", 4);
        var anbyBackground = TempDirectory.WriteBytes(anbyDir, "background.png", 4);
        TempDirectory.WriteFile(
            anbyDir,
            "overlay.toml",
            """
            name = "Anby"
            background-style = "image"
            """);

        var nicoleDir = temp.CreateSubdirectory("Cunning Hares", "Nicole");
        var nicoleC0 = TempDirectory.WriteBytes(nicoleDir, "image-c0.png", 4);
        var nicoleC3 = TempDirectory.WriteBytes(nicoleDir, "image-c3.png", 4);
        var nicoleC6 = TempDirectory.WriteBytes(nicoleDir, "image-c6.png", 4);

        var anby = CreateCharacter("Anby", anbyC0, anbyC3, anbyC6, anbyDir);
        var nicole = CreateCharacter("Nicole", nicoleC0, nicoleC3, nicoleC6, nicoleDir);
        var characters = new[] { anby, nicole };
        var monitor = CreateMonitor(@"\\.\DISPLAY1", adapterLuid: 42);
        var monitors = new[] { monitor };

        using var manager = new RevealManager(InfeasibleDiscovery);

        // C0/C3 -> C0/C6 on matching healthy overlay only requests image-c6 and mindscape
        // (omitting already-uploaded c0, c3, and background.png).
        var liveC0C3 = new Dictionary<string, RevealManager.LiveOverlayDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = new(
                monitor,
                anby,
                LayerVariant.C0,
                LayerVariant.C3,
                Faulted: false,
                HasC6Loaded: false,
                HasMindscapeLoaded: false),
        };
        var toC0C6Config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
            FrontLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C0 },
            BackLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C6 },
        };

        var toC0C6Plan = manager.PlanChanges(toC0C6Config, characters, monitors, liveC0C3);
        Assert.True(toC0C6Plan.TryGetChange(@"\\.\DISPLAY1", out var c0ToC6Change));
        Assert.Equal(
            new[]
            {
                ImageDecoder.NormalizePath(anbyC6),
                ImageDecoder.NormalizePath(mindscapePath),
            },
            c0ToC6Change.ImagePaths);
        Assert.DoesNotContain(ImageDecoder.NormalizePath(anbyC0), c0ToC6Change.ImagePaths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(ImageDecoder.NormalizePath(anbyC3), c0ToC6Change.ImagePaths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(ImageDecoder.NormalizePath(anbyBackground), c0ToC6Change.ImagePaths, StringComparer.OrdinalIgnoreCase);

        // C0/C6 -> C3/C0 when HasC6Loaded && HasMindscapeLoaded requests zero image paths.
        var liveC0C6Loaded = new Dictionary<string, RevealManager.LiveOverlayDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = new(
                monitor,
                anby,
                LayerVariant.C0,
                LayerVariant.C6,
                Faulted: false,
                HasC6Loaded: true,
                HasMindscapeLoaded: true),
        };
        var toC3C0Config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
            FrontLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C3 },
            BackLayers = { [@"\\.\DISPLAY1"] = LayerVariant.C0 },
        };

        var toC3C0Plan = manager.PlanChanges(toC3C0Config, characters, monitors, liveC0C6Loaded);
        Assert.True(toC3C0Plan.TryGetChange(@"\\.\DISPLAY1", out var c6ToC3C0Change));
        Assert.Empty(c6ToC3C0Change.ImagePaths);

        // Character change falls back to full ResolveAssetPaths.
        var expectedFullAnbyC0C6 = DCompRevealOverlay.ResolveAssetPaths(
            new DCompRevealOverlay.AssetRequest(anby, LayerVariant.C0, LayerVariant.C6));
        Assert.Contains(ImageDecoder.NormalizePath(anbyC0), expectedFullAnbyC0C6, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ImageDecoder.NormalizePath(anbyC3), expectedFullAnbyC0C6, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ImageDecoder.NormalizePath(anbyC6), expectedFullAnbyC0C6, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ImageDecoder.NormalizePath(mindscapePath), expectedFullAnbyC0C6, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(ImageDecoder.NormalizePath(anbyBackground), expectedFullAnbyC0C6, StringComparer.OrdinalIgnoreCase);

        var liveOtherCharacter = new Dictionary<string, RevealManager.LiveOverlayDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = new(
                monitor,
                nicole,
                LayerVariant.C0,
                LayerVariant.C3,
                Faulted: false,
                HasC6Loaded: false,
                HasMindscapeLoaded: false),
        };
        var charChangePlan = manager.PlanChanges(toC0C6Config, characters, monitors, liveOtherCharacter);
        Assert.True(charChangePlan.TryGetChange(@"\\.\DISPLAY1", out var charChange));
        Assert.Equal(expectedFullAnbyC0C6, charChange.ImagePaths);

        // Faulted live overlay also falls back to full ResolveAssetPaths.
        var liveFaulted = new Dictionary<string, RevealManager.LiveOverlayDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\\.\DISPLAY1"] = new(
                monitor,
                anby,
                LayerVariant.C0,
                LayerVariant.C3,
                Faulted: true,
                HasC6Loaded: true,
                HasMindscapeLoaded: true),
        };
        var faultedPlan = manager.PlanChanges(toC0C6Config, characters, monitors, liveFaulted);
        Assert.True(faultedPlan.TryGetChange(@"\\.\DISPLAY1", out var faultedChange));
        Assert.Equal(expectedFullAnbyC0C6, faultedChange.ImagePaths);
    }

    [Fact]
    public async Task RevealManager_Dispose_IsIdempotent_AndSafeAfterShutdown()
    {
        var manager = new RevealManager(InfeasibleDiscovery);
        var monitors = new[] { CreateMonitor(@"\\.\DISPLAY1") };
        var characters = new[] { CreateCharacter("Anby") };
        var config = new AppConfig
        {
            Assignments = { [@"\\.\DISPLAY1"] = "Anby" },
        };

        Assert.True(manager.NeedsRecovery(config, characters, monitors));
        Assert.True(await manager.NeedsRecoveryAsync(config, characters, monitors));

        manager.Dispose();
        manager.Dispose();
        manager.Dispose();

        Assert.False(manager.NeedsRecovery(config, characters, monitors));
        Assert.False(await manager.NeedsRecoveryAsync(config, characters, monitors));

        var applyAsyncResult = await manager.ApplyAsync(
            config,
            characters,
            monitors,
            generation: 1,
            CancellationToken.None);
        Assert.True(applyAsyncResult.Cancelled);
        Assert.False(applyAsyncResult.Success);

        var applySyncResult = manager.Apply(config, characters, monitors);
        Assert.True(applySyncResult.Cancelled);
        Assert.False(applySyncResult.Success);
    }

    [Fact]
    public void ResolvePixelsPerUnit_ProducesEqualPhysicalScaleAcrossResolutionsAtSameDiagonal()
    {
        var fhd27 = CreateMonitor(@"\\.\DISPLAY1", width: 1920, height: 1080, dpi: 96);
        var qhd27 = CreateMonitor(@"\\.\DISPLAY2", width: 2560, height: 1440, dpi: 120);
        var uhd27 = CreateMonitor(@"\\.\DISPLAY3", width: 3840, height: 2160, dpi: 144);

        var pxPerCmFhd = RevealManager.ResolvePixelsPerUnit(fhd27, 27.0);
        var pxPerCmQhd = RevealManager.ResolvePixelsPerUnit(qhd27, 27.0);
        var pxPerCmUhd = RevealManager.ResolvePixelsPerUnit(uhd27, 27.0);

        Assert.Equal(pxPerCmFhd * (4.0 / 3.0), pxPerCmQhd, 6);
        Assert.Equal(pxPerCmFhd * 2.0, pxPerCmUhd, 6);

        // 5u radius covers the exact same fraction of the physical screen diagonal on all three monitors.
        var (fhdRadiusPx, _) = RevealManager.ResolveCircleMetrics(fhd27, 5.0, 0.4, 27.0);
        var (qhdRadiusPx, _) = RevealManager.ResolveCircleMetrics(qhd27, 5.0, 0.4, 27.0);
        var (uhdRadiusPx, _) = RevealManager.ResolveCircleMetrics(uhd27, 5.0, 0.4, 27.0);

        var fhdDiagPx = Math.Sqrt((1920.0 * 1920.0) + (1080.0 * 1080.0));
        var qhdDiagPx = Math.Sqrt((2560.0 * 2560.0) + (1440.0 * 1440.0));
        var uhdDiagPx = Math.Sqrt((3840.0 * 3840.0) + (2160.0 * 2160.0));

        Assert.Equal(fhdRadiusPx / fhdDiagPx, qhdRadiusPx / qhdDiagPx, 5);
        Assert.Equal(fhdRadiusPx / fhdDiagPx, uhdRadiusPx / uhdDiagPx, 5);
    }

    [Fact]
    public void ResolvePixelsPerUnit_ScalesInverselyWithDiagonal_FallsBackOnInvalidBounds_AndClampsExtremes()
    {
        var qhd = CreateMonitor(@"\\.\DISPLAY1", width: 2560, height: 1440);
        var pxAt24 = RevealManager.ResolvePixelsPerUnit(qhd, 24.0);
        var pxAt32 = RevealManager.ResolvePixelsPerUnit(qhd, 32.0);
        Assert.Equal(pxAt24 * (24.0 / 32.0), pxAt32, 6);

        // Null or zero-dimension monitor bounds fall back to DipsPerCm.
        Assert.Equal(AppConfig.DipsPerCm, RevealManager.ResolvePixelsPerUnit(null, 27.0), 6);
        Assert.Equal(
            AppConfig.DipsPerCm,
            RevealManager.ResolvePixelsPerUnit(CreateMonitor(width: 0, height: 1080), 27.0),
            6);
        Assert.Equal(
            AppConfig.DipsPerCm,
            RevealManager.ResolvePixelsPerUnit(CreateMonitor(width: 1920, height: 0), 27.0),
            6);

        // Non-finite or non-positive diagonal falls back to 27.0".
        var expectedDefaultQhd = RevealManager.ResolvePixelsPerUnit(qhd, AppConfig.DefaultMonitorDiagonalInches);
        Assert.Equal(expectedDefaultQhd, RevealManager.ResolvePixelsPerUnit(qhd, 0.0), 6);
        Assert.Equal(expectedDefaultQhd, RevealManager.ResolvePixelsPerUnit(qhd, -15.0), 6);
        Assert.Equal(expectedDefaultQhd, RevealManager.ResolvePixelsPerUnit(qhd, double.PositiveInfinity), 6);

        // Extreme monitor density clamps within [MinPixelsPerUnit, MaxPixelsPerUnit].
        var tinyLowResHugeMonitor = CreateMonitor(width: 640, height: 480);
        Assert.Equal(
            RevealManager.MinPixelsPerUnit,
            RevealManager.ResolvePixelsPerUnit(tinyLowResHugeMonitor, AppConfig.MaxMonitorDiagonalInches),
            6);

        var denseSmallMonitor = CreateMonitor(width: 7680, height: 4320);
        Assert.Equal(
            RevealManager.MaxPixelsPerUnit,
            RevealManager.ResolvePixelsPerUnit(denseSmallMonitor, AppConfig.MinMonitorDiagonalInches),
            6);
    }

    [Fact]
    public void ResolveCircleMetrics_ComputesProportionalPixels_AndEnforcesRadiusGreaterThanFeather()
    {
        var fhd27 = CreateMonitor(@"\\.\DISPLAY1", width: 1920, height: 1080);
        var pxPerUnit = RevealManager.ResolvePixelsPerUnit(fhd27, 27.0);

        var (radiusPx, featherPx) = RevealManager.ResolveCircleMetrics(fhd27, 5.0, 0.4, 27.0);
        Assert.Equal((float)(5.0 * pxPerUnit), radiusPx, 3);
        Assert.Equal((float)(0.4 * pxPerUnit), featherPx, 3);
        Assert.True(radiusPx > featherPx);

        // Zero edge blur is allowed and produces 0 feather.
        var (zeroBlurRadiusPx, zeroBlurFeatherPx) = RevealManager.ResolveCircleMetrics(fhd27, 5.0, 0.0, 27.0);
        Assert.Equal(0f, zeroBlurFeatherPx);
        Assert.Equal((float)(5.0 * pxPerUnit), zeroBlurRadiusPx, 3);

        // When feather meets or exceeds radius (e.g. min radius 1.5u vs max blur 2.0u),
        // RadiusPx stays strictly larger than FeatherPx by +1px.
        var (clampedRadiusPx, clampedFeatherPx) = RevealManager.ResolveCircleMetrics(fhd27, 1.5, 2.0, 27.0);
        Assert.Equal((float)(2.0 * pxPerUnit), clampedFeatherPx, 3);
        Assert.Equal(clampedFeatherPx + 1f, clampedRadiusPx, 3);
        Assert.True(clampedRadiusPx > clampedFeatherPx);

        // Out-of-range inputs clamp to [MinRadiusUnits, MaxRadiusUnits] / [MinEdgeBlurUnits, MaxEdgeBlurUnits]
        // and still uphold RadiusPx > FeatherPx.
        var (outOfRangeRadiusPx, outOfRangeFeatherPx) = RevealManager.ResolveCircleMetrics(fhd27, 0.1, 10.0, 27.0);
        Assert.Equal(clampedFeatherPx, outOfRangeFeatherPx, 3);
        Assert.Equal(clampedRadiusPx, outOfRangeRadiusPx, 3);
        Assert.True(outOfRangeRadiusPx > outOfRangeFeatherPx);

        // Non-finite metrics fall back to defaults.
        var (nanRadiusPx, nanFeatherPx) = RevealManager.ResolveCircleMetrics(fhd27, double.NaN, double.NegativeInfinity, 27.0);
        Assert.Equal(radiusPx, nanRadiusPx, 3);
        Assert.Equal(featherPx, nanFeatherPx, 3);
    }

    [Fact]
    public void CircleIntersectsMonitor_AccountsForPerMonitorPhysicalPpiAcrossSeam()
    {
        // Left: 24" 1080p (~36.14 px/cm -> 5.4u reach ~195.1px)
        // Right: 27" 4K (~64.24 px/cm -> 5.4u reach ~346.9px)
        var leftMonitor = CreateMonitor(@"\\.\DISPLAY1", left: 0, top: 0, width: 1920, height: 1080);
        var rightMonitor = CreateMonitor(@"\\.\DISPLAY2", left: 1920, top: 0, width: 3840, height: 2160, isPrimary: false);

        var (leftRadiusPx, leftFeatherPx) = RevealManager.ResolveCircleMetrics(leftMonitor, 5.0, 0.4, 24.0);
        var (rightRadiusPx, rightFeatherPx) = RevealManager.ResolveCircleMetrics(rightMonitor, 5.0, 0.4, 27.0);

        Assert.InRange(leftRadiusPx + leftFeatherPx, 190f, 200f);
        Assert.InRange(rightRadiusPx + rightFeatherPx, 340f, 355f);

        // Cursor 250px left of the seam: inside leftMonitor, and within rightMonitor's higher-PPI pixel reach.
        Assert.True(RevealManager.CircleIntersectsMonitor(1920 - 250, 500, leftMonitor, leftRadiusPx, leftFeatherPx));
        Assert.True(RevealManager.CircleIntersectsMonitor(1920 - 250, 500, rightMonitor, rightRadiusPx, rightFeatherPx));

        // Cursor 250px right of the seam: inside rightMonitor, but outside leftMonitor's smaller pixel reach.
        Assert.False(RevealManager.CircleIntersectsMonitor(1920 + 250, 500, leftMonitor, leftRadiusPx, leftFeatherPx));
        Assert.True(RevealManager.CircleIntersectsMonitor(1920 + 250, 500, rightMonitor, rightRadiusPx, rightFeatherPx));

        // Cursor 400px left of the seam: outside rightMonitor's reach as well.
        Assert.False(RevealManager.CircleIntersectsMonitor(1920 - 400, 500, rightMonitor, rightRadiusPx, rightFeatherPx));
    }
}
