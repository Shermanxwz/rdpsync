// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM
{
    public static class AppVersion
    {
        public const uint Major = 1;
        public const uint Minor = 5;
        public const uint Patch = 0;
        public const uint Build = 0;
        public const string BuildDate = "2026-12-11";
        public const string PreRelease = "";

        public static readonly System.Version VersionData = new((int)Major, (int)Minor, (int)Patch, (int)Build);
        public static string Version => VersionData.ToString(Build == 0 ? 3 : 4)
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
