using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class FileSystemSafetyTests
{
    [Theory]
    [InlineData(@"bin\xrEngine.exe")]
    [InlineData(@"folder.with..dots\game.exe")]
    public void ResolvePathInsideAcceptsSafeRelativePaths(string relativePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherTests", Guid.NewGuid().ToString("N"));

        var resolved = FileSystemSafety.ResolvePathInside(root, relativePath, "Executable");

        Assert.True(FileSystemSafety.IsDirectoryInside(resolved, root));
    }

    [Theory]
    [InlineData(@"..\outside.exe")]
    [InlineData(@"bin\..\..\outside.exe")]
    [InlineData(@"C:\Windows\notepad.exe")]
    [InlineData(@".")]
    [InlineData(@"gamedata\CON")]
    [InlineData(@"gamedata\nul.ltx")]
    [InlineData(@"gamedata\COM1.ini")]
    [InlineData(@"gamedata\LPT9.cfg")]
    [InlineData(@"gamedata\file.ltx:stream")]
    [InlineData(@"gamedata\*.ltx")]
    [InlineData(@"gamedata\bad.")]
    [InlineData(@"gamedata\bad ")]
    public void ResolvePathInsideRejectsPathsOutsideRoot(string relativePath)
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherTests", Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidOperationException>(
            () => FileSystemSafety.ResolvePathInside(root, relativePath, "Executable"));
    }

    [Fact]
    public void DeleteDirectoryContentsDeletesManagedDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "StalkerModLauncherTests", Guid.NewGuid().ToString("N"));
        var child = Path.Combine(root, "profile");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "file.txt"), "test");

        FileSystemSafety.DeleteDirectoryContents(child, root);

        Assert.False(Directory.Exists(child));
    }

    [Fact]
    public void DeleteDirectoryContentsRejectsDirectoryOutsideAllowedRoot()
    {
        var allowedRoot = Path.Combine(Path.GetTempPath(), "StalkerModLauncherTests", Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "StalkerModLauncherTests", Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidOperationException>(
            () => FileSystemSafety.DeleteDirectoryContents(outside, allowedRoot));
    }
}
