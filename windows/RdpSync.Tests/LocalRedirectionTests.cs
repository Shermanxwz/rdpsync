// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using _1RM.Model.Protocol;
using _1RM.Service.Sync;
using _1RM.Utils.RdpFile;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RdpSync.Tests;

[TestClass]
public sealed class LocalRedirectionTests
{
    private static void AssertPrivate(RdpConfig file, int expectedClipboard = 1)
    {
        Assert.AreEqual(0, file.RedirectDrives);
        Assert.AreEqual(expectedClipboard, file.RedirectClipboard);
        Assert.AreEqual(0, file.RedirectComPorts);
        Assert.AreEqual(0, file.RedirectPosDevices);
        Assert.AreEqual(0, file.RedirectPrinters);
        Assert.AreEqual(0, file.RedirectSmartCards);
        Assert.AreEqual(0, file.AudioCaptureMode);
        Assert.AreEqual("", file.DriveStoreDirect);
        Assert.AreEqual("", file.CameraStoreDirect);
        Assert.AreEqual("", file.DeviceStoreDirect);
        var lines = file.ToString().Split(Environment.NewLine);
        CollectionAssert.Contains(lines, "drivestoredirect:s:");
        CollectionAssert.Contains(lines, "camerastoredirect:s:");
        CollectionAssert.Contains(lines, "devicestoredirect:s:");
    }

    [TestMethod]
    public void MissingPropertiesNeverBecomeLocalResourceGrants()
    {
        AssertPrivate(new RDP().ToRdpConfig());
        AssertPrivate(JsonConvert.DeserializeObject<RDP>("{}")!.ToRdpConfig());
        AssertPrivate(new RdpApp().ToRdpConfig());
    }

    [TestMethod]
    public void LocalSettingsStayIndependentAndAreNeverGrantedByAnImportedFile()
    {
        var local = new RDP { Address = "fixture.invalid", EnableRedirectDrivesPlugIn = true };
        var later = local.ToRdpConfig();
        Assert.AreEqual("DynamicDrives", later.DriveStoreDirect);
        Assert.AreEqual("", later.DeviceStoreDirect);
        Assert.AreEqual("", later.CameraStoreDirect);

        local.EnableDiskDrives = true;
        local.EnableRedirectDrivesPlugIn = false;
        var current = local.ToRdpConfig();
        Assert.IsFalse(current.DriveStoreDirect.Contains('*'));
        Assert.IsFalse(current.DriveStoreDirect.Contains("DynamicDrives"));
        Assert.AreEqual("", current.CameraStoreDirect);

        local.EnableRedirectDrivesPlugIn = true;
        local.EnableRedirectCameras = true;
        local.EnableAudioCapture = true;
        local.EnableClipboard = true;
        var all = JsonConvert.DeserializeObject<RDP>(JsonConvert.SerializeObject(local))!.ToRdpConfig();
        Assert.AreEqual("*", all.DriveStoreDirect);
        Assert.AreEqual("*", all.CameraStoreDirect);
        Assert.AreEqual(1, all.AudioCaptureMode);
        Assert.AreEqual(1, all.RedirectClipboard);
        Assert.AreEqual("", all.DeviceStoreDirect);
        var imported = RDP.FromRdpConfig(all, new List<string> { "" });
        Assert.AreEqual(local.Address, imported.Address);
        AssertPrivate(imported.ToRdpConfig());
    }

    [TestMethod]
    public void MetadataStaysOnASingleLineInBothImportAndExport()
    {
        foreach (var field in new[] { "name", "host", "domain", "username", "rdpServerName" })
        {
            var item = new JObject { ["host"] = "fixture.invalid", ["username"] = "tester" };
            item[field] = "first\r\nsecond";
            Assert.ThrowsException<WebDavSyncException>(() =>
                RdpSyncWebDavManager.ParseRemoteRecords(new[] { item }, false));
        }
        var file = new RdpConfig("test", "fixture.invalid", "first\nsecond", "");
        Assert.ThrowsException<InvalidDataException>(() => file.ToString());
    }
}
