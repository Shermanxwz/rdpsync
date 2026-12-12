// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RdpSync.Platform;

namespace RdpSync.Tests;

[TestClass, DoNotParallelize]
public sealed class PrivateDiagnosticsTests
{
    [TestMethod]
    public void NestedErrorsDoNotLeaveConnectionValuesInFilesOrShareableReports()
    {
        string canary = Guid.NewGuid().ToString("N");
        var failure = new HttpRequestException($"https://{canary}@example.invalid/dav/{canary}",
            new IOException($"Invalid credential JSON: {canary}"));
        failure.Data["details"] = canary;
        failure.Source = canary;
        string folder = Directory.CreateTempSubdirectory("diagnostic-test-").FullName;
        var previousLevel = PrivateDiagnostics.Minimum;
        var previousPath = PrivateDiagnostics.FileName;
        try
        {
            string path = Path.Combine(folder, canary + ".log");
            PrivateDiagnostics.FileName = path;
            PrivateDiagnostics.Minimum = PrivateDiagnostics.Level.Disabled;
            PrivateDiagnostics.Record(PrivateDiagnostics.Level.Fatal, failure);
            Assert.IsFalse(File.Exists(path));
            PrivateDiagnostics.Minimum = PrivateDiagnostics.Level.Warning;
            PrivateDiagnostics.Record(PrivateDiagnostics.Level.Info, failure);
            Assert.IsFalse(File.Exists(path));
            PrivateDiagnostics.Record(PrivateDiagnostics.Level.Error, failure);
            string log = File.ReadAllText(path);
            string report = PrivateDiagnostics.Report(failure);
            StringAssert.Contains(log, "network");
            StringAssert.Contains(report, "network");
            StringAssert.Contains(report, "io");
            Assert.IsFalse((log + report).Contains(canary));
            Assert.IsFalse((log + report).Contains(folder));
            Assert.IsFalse(report.Contains(nameof(NestedErrorsDoNotLeaveConnectionValuesInFilesOrShareableReports)));
            Assert.IsFalse(report.Contains(log));
            PrivateDiagnostics.FileName = folder;
            PrivateDiagnostics.Record(PrivateDiagnostics.Level.Error, failure); // unwritable destination
        }
        finally
        {
            PrivateDiagnostics.Minimum = previousLevel;
            PrivateDiagnostics.FileName = previousPath;
            Directory.Delete(folder, true);
        }
    }
}
