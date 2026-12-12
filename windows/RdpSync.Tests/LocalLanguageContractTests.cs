// SPDX-License-Identifier: GPL-3.0-only
using _1RM.Service;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class LocalLanguageContractTests
{
    private enum TestCaption { Example }

    [TestMethod]
    public void UnconfiguredLanguageServicePreservesEnumAndStringKeys()
    {
        IRdpSyncLanguageService language = new MockLanguageService();
        Assert.AreEqual("Example", language.Translate(TestCaption.Example));
        Assert.AreEqual("Unknown translation key", language.Translate("Unknown translation key"));
    }

    [TestMethod]
    public void UnconfiguredLanguageServiceDoesNotInterpolateIntoMissingTemplate()
    {
        IRdpSyncLanguageService language = new MockLanguageService();
        const string untranslated = "Unavailable {0}";
        Assert.AreEqual(untranslated, language.Translate(untranslated, "example"));
    }
}
