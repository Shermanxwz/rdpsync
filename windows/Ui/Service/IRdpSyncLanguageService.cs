// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.Service;

/// <summary>Application-owned translation contract, based on RdpSync's consumers.</summary>
public interface IRdpSyncLanguageService
{
    void AddXamlLanguageResources(string code, string fullName);
    string Translate(Enum key);
    string Translate(string key);
    string Translate(string key, params object[] parameters);
}
