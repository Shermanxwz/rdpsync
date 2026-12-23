// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM
{
    public static class AppVersion
    {
        public const string BuildDate = "2026-12-23";
        public const string PreRelease = "";

        // About, diagnostics and update comparisons must use the version shipped in the executable.
        public static readonly System.Version VersionData = typeof(AppVersion).Assembly.GetName().Version
            ?? throw new InvalidOperationException("The application assembly has no version.");
        public static string Version => VersionData.ToString(VersionData.Revision > 0 ? 4 : 3)
            + (string.IsNullOrEmpty(PreRelease) ? "" : "-" + PreRelease);

        public static string[] UpdateCheckUrls => new[]
        {
            "https://github.com/Shermanxwz/rdpsync/releases",
        };

        public static string[] UpdatePublishUrls => new[]
        {
            "https://github.com/Shermanxwz/rdpsync/releases",
        };
    }
}
