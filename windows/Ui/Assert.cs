namespace _1RM
{
    public static class Assert
    {
        private const string APP_NAME_RAW = "RdpSync";
#if DEBUG
        public const string APP_NAME = $"{APP_NAME_RAW}_Debug";
        public const string APP_DISPLAY_NAME = APP_NAME;
#else
        public const string APP_NAME = $"{APP_NAME_RAW}";
        public const string APP_DISPLAY_NAME = APP_NAME;
#endif
    }
}
