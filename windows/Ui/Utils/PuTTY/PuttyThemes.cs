// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using _1RM.Utils.PuTTY.Model;

namespace _1RM.Utils.PuTTY;

public static class PuttyThemes
{
    public static Dictionary<string, List<PuttyConfigKeyValuePair>> Themes { get; } =
        new(StringComparer.Ordinal) { ["RdpSync Dark"] = new()
        {
            new() { Key = "Colour0", Value = "229,238,243" },
            new() { Key = "Colour2", Value = "17,24,39" },
            new() { Key = "Colour9", Value = "251,113,133" },
            new() { Key = "Colour10", Value = "45,212,191" },
            new() { Key = "Colour11", Value = "167,243,208" },
            new() { Key = "Colour15", Value = "125,211,252" },
        } };
}
