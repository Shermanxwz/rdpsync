// SPDX-License-Identifier: GPL-3.0-only
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Platform;

namespace RdpSync.Tests;

[TestClass]
public sealed class LocalFileDialogsTests
{
    [TestMethod]
    public void PortableSelectionIsOnlyRelativeWithinTheAppDirectory()
    {
        Assert.AreEqual(@"keys\example.ppk", LocalFileDialogs.ForDisplay(@"C:\App\keys\example.ppk", @"C:\App"));
        Assert.AreEqual(@"C:\Application\outside.ppk", LocalFileDialogs.ForDisplay(@"C:\Application\outside.ppk", @"C:\App"));
        Assert.AreEqual(@"C:\outside.ppk", LocalFileDialogs.ForDisplay(@"C:\outside.ppk", @"C:\App"));
        Assert.AreEqual(@"D:\keys\example.ppk", LocalFileDialogs.ForDisplay(@"D:\keys\example.ppk", @"C:\App"));
        Assert.AreEqual(@"C:\App", LocalFileDialogs.ForDisplay(@"C:\App", @"C:\App"));
    }

    [TestMethod]
    public void SuggestionsAreLeafNamesAndDoNotCarryAnImportedShareOrDevicePath()
    {
        Assert.AreEqual("example key.ppk", LocalFileDialogs.SuggestedLeaf(@"\\server\share\example key.ppk"));
        Assert.AreEqual("my report.log.md", LocalFileDialogs.SuggestedLeaf(@"C:\App\my report.log.md"));
        Assert.AreEqual("target.rdp", LocalFileDialogs.SuggestedLeaf("target.rdp"));
        Assert.IsNull(LocalFileDialogs.SuggestedLeaf(@"C:\App\"));
        Assert.IsNull(LocalFileDialogs.SuggestedLeaf(".."));
        Assert.IsNull(LocalFileDialogs.SuggestedLeaf("a:b"));
    }

    [TestMethod]
    public void PrivateDeviceAndShellNamespacesAreNotFilesystemPaths()
    {
        foreach (var invalid in new[] { @"\\?\C:\App\key.ppk", @"\\.\pipe\Example",
            "//?/C:/App/key.ppk", "shell:AppsFolder", "https://example.invalid/", @"C:\App\key.ppk:secret", @"C:key.ppk" })
        {
            Assert.IsNull(LocalFileDialogs.NormalizeFilePath(invalid, allowUnc: false), invalid);
            Assert.IsNull(LocalFileDialogs.NormalizeFilePath(invalid, allowUnc: true), invalid);
        }
    }

    [TestMethod]
    public void UncIsNotAnAutomaticDirectorySuggestion()
    {
        const string explicitReveal = @"\\server\share\file.txt";
        Assert.IsNull(LocalFileDialogs.NormalizeFilePath(explicitReveal, allowUnc: false));
        Assert.AreEqual(explicitReveal, LocalFileDialogs.NormalizeFilePath(explicitReveal, allowUnc: true));
        Assert.AreEqual(@"C:\App\keys", LocalFileDialogs.NormalizeFilePath("C:/App/keys", allowUnc: false));
    }
}
