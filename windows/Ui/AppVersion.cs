using static Shawn.Utils.VersionHelper;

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

        public static readonly Version VersionData = new Version(Major, Minor, Patch, Build, PreRelease);
        public static string Version => VersionData.ToString();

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
