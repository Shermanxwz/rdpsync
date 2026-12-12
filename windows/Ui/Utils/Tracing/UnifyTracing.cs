using System;
using System.Collections.Generic;
using Shawn.Utils;

namespace _1RM.Utils.Tracing
{
    internal static class UnifyTracing
    {
        public static void Init()
        {
            // RdpSync disables all third-party telemetry (AppCenter / Sentry).
        }

        public static void Error(Exception e, IDictionary<string, string>? properties = null, Dictionary<string, string>? attachments = null)
        {
            LocalDiagnostics.Record(LocalDiagnostics.Level.Error, e);
        }

        public static void TraceSpecial(Dictionary<string, string> kys)
        {
        }

        public static void TraceSessionOpen(string protocol, string via)
        {
        }
    }
}
