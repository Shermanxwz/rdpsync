// SPDX-License-Identifier: GPL-3.0-only
using _1RM.Service;
using Xunit;

namespace RdpSync.Tests;

public sealed class LocalLanguageContractTests
{
    private enum TestCaption { Example }

    [Fact]
    public void UnconfiguredLanguageServicePreservesEnumAndStringKeys()
    {
        IRdpSyncLanguageService language = new MockLanguageService();
        Assert.Equal("Example", language.Translate(TestCaption.Example));
        Assert.Equal("Unknown translation key", language.Translate("Unknown translation key"));
    }

    [Fact]
    public void UnconfiguredLanguageServiceDoesNotInterpolateIntoMissingTemplate()
    {
        IRdpSyncLanguageService language = new MockLanguageService();
        const string untranslated = "Unavailable {0}";
        Assert.Equal(untranslated, language.Translate(untranslated, "example"));
    }
}
