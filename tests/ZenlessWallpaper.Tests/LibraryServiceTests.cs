using ZenlessWallpaper.Services;

namespace ZenlessWallpaper.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "ZenlessWallpaper.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string CreateSubdirectory(params string[] segments)
    {
        var fullPath = System.IO.Path.Combine(new[] { Path }.Concat(segments).ToArray());
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    public static string WriteFile(string directory, string fileName, string content = "")
    {
        Directory.CreateDirectory(directory);
        var filePath = System.IO.Path.Combine(directory, fileName);
        File.WriteAllText(filePath, content);
        return filePath;
    }

    public static string WriteBytes(string directory, string fileName, int length)
    {
        Directory.CreateDirectory(directory);
        var filePath = System.IO.Path.Combine(directory, fileName);
        File.WriteAllBytes(filePath, new byte[length]);
        return filePath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test folders.
        }
    }
}

public sealed class LibraryServiceTests
{
    [Fact]
    public void Scan_IgnoresMisnamedImageFiles_AndResolvesCanonicalNamesRegardlessOfCreationOrder()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Cunning Hares", "Anby");

        // Misnamed layers are created first and must never fill a slot.
        TempDirectory.WriteBytes(charDir, "IMAGE-C1.PNG", 10);
        TempDirectory.WriteBytes(charDir, "image-c4.png", 10);
        TempDirectory.WriteBytes(charDir, "image-c7.png", 10);
        var expectedBase = TempDirectory.WriteBytes(charDir, "image-c0.png", 20);
        var expectedReveal = TempDirectory.WriteBytes(charDir, "image-c3.png", 30);
        var expectedC6 = TempDirectory.WriteBytes(charDir, "image-c6.png", 40);

        var entries = new LibraryService().Scan(temp.Path);

        var entry = Assert.Single(entries);
        Assert.Equal("Anby", entry.Name);
        Assert.Equal("Cunning Hares", entry.Faction);
        Assert.Equal(new[] { "Cunning Hares" }, entry.FolderSegments);
        Assert.Equal(Path.GetFullPath(expectedBase), entry.BaseImagePath);
        Assert.Equal(Path.GetFullPath(expectedReveal), entry.RevealImagePath);
        Assert.Equal(Path.GetFullPath(expectedC6), entry.C6ImagePath);
        Assert.True(entry.HasImages);
        Assert.True(entry.HasBaseImage);
        Assert.True(entry.HasRevealImage);
        Assert.True(entry.HasC6Image);
        Assert.False(entry.HasSidecar);
        Assert.True(entry.IsArtworkComplete);
        Assert.Empty(entry.MissingArtwork);
    }

    [Fact]
    public void Scan_DoesNotQualifyFoldersThatOnlyContainMisnamedImages()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Belobog", "Grace");

        TempDirectory.WriteBytes(charDir, "image-c1.png", 12);
        TempDirectory.WriteBytes(charDir, "image-c4.png", 24);
        TempDirectory.WriteBytes(charDir, "image-c7.png", 36);

        var entries = new LibraryService().Scan(temp.Path);

        Assert.Empty(entries);
    }

    [Fact]
    public void Scan_ReportsMisnamedLayerAsMissingCanonicalFile()
    {
        using var temp = new TempDirectory();
        var charDir = temp.CreateSubdirectory("Cunning Hares", "Anby");

        var basePath = TempDirectory.WriteBytes(charDir, "image-c0.png", 10);
        var revealPath = TempDirectory.WriteBytes(charDir, "image-c3.png", 20);
        TempDirectory.WriteBytes(charDir, "image-c7.png", 30);

        var entries = new LibraryService().Scan(temp.Path);

        var entry = Assert.Single(entries);
        Assert.Equal(Path.GetFullPath(basePath), entry.BaseImagePath);
        Assert.Equal(Path.GetFullPath(revealPath), entry.RevealImagePath);
        Assert.Null(entry.C6ImagePath);
        Assert.False(entry.HasC6Image);
        Assert.False(entry.IsArtworkComplete);
        Assert.Equal(new[] { "image-c6.png" }, entry.MissingArtwork);
    }

    [Fact]
    public void Scan_PartialFolders_AreNotNulledOut_AndReportMissingArtworkInFixedOrder()
    {
        using var temp = new TempDirectory();

        var c6OnlyDir = temp.CreateSubdirectory("FactionA", "C6Only");
        var c6OnlyPath = TempDirectory.WriteBytes(c6OnlyDir, "image-c6.png", 16);

        var c0AndC6Dir = temp.CreateSubdirectory("FactionA", "BaseAndC6");
        var basePath = TempDirectory.WriteBytes(c0AndC6Dir, "image-c0.png", 16);
        var c6Path = TempDirectory.WriteBytes(c0AndC6Dir, "image-c6.png", 16);

        var revealOnlyDir = temp.CreateSubdirectory("FactionA", "RevealOnly");
        var revealAltPath = TempDirectory.WriteBytes(revealOnlyDir, "image-c3.png", 16);

        var sidecarOnlyDir = temp.CreateSubdirectory("FactionA", "SidecarOnly");
        TempDirectory.WriteFile(sidecarOnlyDir, "overlay.toml", "name = \"Sidecar Display\"\n");

        var unrelatedDir = temp.CreateSubdirectory("FactionA", "Unrelated");
        TempDirectory.WriteFile(unrelatedDir, "notes.txt", "ignore me");

        var entries = new LibraryService().Scan(temp.Path);

        Assert.Equal(4, entries.Count);

        var c6Only = entries.Single(e => e.Name == "C6Only");
        Assert.True(c6Only.HasImages);
        Assert.Null(c6Only.BaseImagePath);
        Assert.Null(c6Only.RevealImagePath);
        Assert.Equal(Path.GetFullPath(c6OnlyPath), c6Only.C6ImagePath);
        Assert.False(c6Only.HasBaseImage);
        Assert.False(c6Only.HasRevealImage);
        Assert.True(c6Only.HasC6Image);
        Assert.False(c6Only.IsArtworkComplete);
        Assert.Equal(new[] { "image-c0.png", "image-c3.png" }, c6Only.MissingArtwork);

        var baseAndC6 = entries.Single(e => e.Name == "BaseAndC6");
        Assert.True(baseAndC6.HasImages);
        Assert.Equal(Path.GetFullPath(basePath), baseAndC6.BaseImagePath);
        Assert.Null(baseAndC6.RevealImagePath);
        Assert.Equal(Path.GetFullPath(c6Path), baseAndC6.C6ImagePath);
        Assert.True(baseAndC6.HasBaseImage);
        Assert.False(baseAndC6.HasRevealImage);
        Assert.True(baseAndC6.HasC6Image);
        Assert.Equal(new[] { "image-c3.png" }, baseAndC6.MissingArtwork);

        var revealOnly = entries.Single(e => e.Name == "RevealOnly");
        Assert.True(revealOnly.HasImages);
        Assert.Null(revealOnly.BaseImagePath);
        Assert.Equal(Path.GetFullPath(revealAltPath), revealOnly.RevealImagePath);
        Assert.Null(revealOnly.C6ImagePath);
        Assert.Equal(new[] { "image-c0.png", "image-c6.png" }, revealOnly.MissingArtwork);

        var sidecarOnly = entries.Single(e => e.Name == "SidecarOnly");
        Assert.False(sidecarOnly.HasImages);
        Assert.True(sidecarOnly.HasSidecar);
        Assert.Null(sidecarOnly.BaseImagePath);
        Assert.Null(sidecarOnly.RevealImagePath);
        Assert.Null(sidecarOnly.C6ImagePath);
        Assert.Equal("SIDECAR DISPLAY", sidecarOnly.DisplayName);
        Assert.Equal(new[] { "image-c0.png", "image-c3.png", "image-c6.png" }, sidecarOnly.MissingArtwork);
    }

    [Fact]
    public void Inspect_MatchesScanArtworkFolders_AndSkipsSidecarOnlyFolders()
    {
        using var temp = new TempDirectory();

        var completeDir = temp.CreateSubdirectory("Faction", "Alpha");
        TempDirectory.WriteBytes(completeDir, "image-c0.png", 11);
        TempDirectory.WriteBytes(completeDir, "image-c3.png", 22);
        TempDirectory.WriteBytes(completeDir, "image-c6.png", 33);

        var misnamedOnlyDir = temp.CreateSubdirectory("Faction", "Beta");
        TempDirectory.WriteBytes(misnamedOnlyDir, "image-c7.png", 44);

        var sidecarOnlyDir = temp.CreateSubdirectory("Faction", "Gamma");
        TempDirectory.WriteFile(sidecarOnlyDir, "overlay.toml", "name = \"Gamma\"\n");

        var service = new LibraryService();
        var scannedWithImages = service.Scan(temp.Path).Where(e => e.HasImages).ToList();
        var inspected = service.Inspect(temp.Path);

        Assert.Equal(
            scannedWithImages.Select(e => e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase),
            inspected.Select(s => s.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

        var alpha = inspected.Single(s => s.Name == "Alpha");
        Assert.True(alpha.HasBase);
        Assert.True(alpha.HasReveal);
        Assert.True(alpha.HasPair);
        Assert.Equal(11, alpha.BaseBytes);
        Assert.Equal(22, alpha.RevealBytes);

        Assert.DoesNotContain(inspected, status => status.Name == "Beta");
    }

    [Fact]
    public void CountImmediatePairFolders_MatchesScanQualificationForDirectChildren()
    {
        using var temp = new TempDirectory();

        // Qualifies: base only
        var child1 = temp.CreateSubdirectory("ChildBase");
        TempDirectory.WriteBytes(child1, "image-c0.png", 5);

        // Qualifies: C6 only
        var child2 = temp.CreateSubdirectory("ChildC6Only");
        TempDirectory.WriteBytes(child2, "image-c6.png", 5);

        // Does not qualify: misnamed image only
        var childMisnamed = temp.CreateSubdirectory("ChildMisnamed");
        TempDirectory.WriteBytes(childMisnamed, "image-c7.png", 5);

        // Qualifies: overlay.toml only
        var child3 = temp.CreateSubdirectory("ChildSidecar");
        TempDirectory.WriteFile(child3, "overlay.toml", "name = \"Test\"\n");

        // Does not qualify: unrelated file only, even though a grandchild has artwork
        var nonQualifyingParent = temp.CreateSubdirectory("FactionParent");
        TempDirectory.WriteFile(nonQualifyingParent, "readme.txt", "faction");
        var grandchild = temp.CreateSubdirectory("FactionParent", "Grandchild");
        TempDirectory.WriteBytes(grandchild, "image-c0.png", 5);

        // Skipped directory names must be ignored even if they contain artwork
        var skippedBin = temp.CreateSubdirectory("bin");
        TempDirectory.WriteBytes(skippedBin, "image-c0.png", 5);
        var skippedObj = temp.CreateSubdirectory("obj");
        TempDirectory.WriteBytes(skippedObj, "image-c3.png", 5);

        var immediateCount = LibraryService.CountImmediatePairFolders(temp.Path);
        var scanImmediateMatches = new LibraryService()
            .Scan(temp.Path)
            .Count(entry => string.Equals(
                Path.GetDirectoryName(entry.FolderPath),
                temp.Path,
                StringComparison.OrdinalIgnoreCase));

        Assert.Equal(3, immediateCount);
        Assert.Equal(scanImmediateMatches, immediateCount);
    }

    [Fact]
    public void CountArtworkCoverage_UsesSidecarEntriesWhenPresent_AndFallsBackOtherwise()
    {
        using var temp = new TempDirectory();

        var withSidecarComplete = temp.CreateSubdirectory("F", "Complete");
        TempDirectory.WriteBytes(withSidecarComplete, "image-c0.png", 1);
        TempDirectory.WriteBytes(withSidecarComplete, "image-c3.png", 1);
        TempDirectory.WriteBytes(withSidecarComplete, "image-c6.png", 1);
        TempDirectory.WriteFile(withSidecarComplete, "overlay.toml", "name = \"Complete\"\n");

        var withSidecarIncomplete = temp.CreateSubdirectory("F", "Incomplete");
        TempDirectory.WriteBytes(withSidecarIncomplete, "image-c0.png", 1);
        TempDirectory.WriteFile(withSidecarIncomplete, "overlay.toml", "name = \"Incomplete\"\n");

        var strayNoSidecar = temp.CreateSubdirectory("F", "Stray");
        TempDirectory.WriteBytes(strayNoSidecar, "image-c6.png", 1);

        var service = new LibraryService();
        var entries = service.Scan(temp.Path);
        var coverage = LibraryService.CountArtworkCoverage(entries);

        Assert.Equal((1, 2, 1), coverage);

        // Without sidecars, all scanned entries are counted.
        File.Delete(Path.Combine(withSidecarComplete, "overlay.toml"));
        File.Delete(Path.Combine(withSidecarIncomplete, "overlay.toml"));
        var noSidecarEntries = service.Scan(temp.Path);
        var fallbackCoverage = LibraryService.CountArtworkCoverage(noSidecarEntries);

        Assert.Equal((1, 3, 2), fallbackCoverage);
    }
}
