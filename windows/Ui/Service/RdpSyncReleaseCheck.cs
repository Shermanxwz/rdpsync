// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace _1RM.Service;

public static class LocalReleaseVersion
{
    // Historic persisted acknowledgement fields may include v, a fourth build component,
    // or the old explicit ! marker. Preserve the raw persisted strings.
    private static readonly Regex Format = new(
        @"\A!?v?([0-9]{1,10})(?:\.([0-9]{1,10}))?(?:\.([0-9]{1,10}))?(?:\.([0-9]{1,10}))?!?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static Version ParseAcknowledgement(string? raw) =>
        TryParse(raw?.Trim(), out var value, out _) ? value : new Version(0, 0, 0, 0);

    internal static bool TryParse(string? raw, out Version version, out int componentCount)
    {
        version = new Version(0, 0, 0, 0);
        componentCount = 0;
        if (raw == null || raw.Length is 0 or > 48) return false;
        var match = Format.Match(raw);
        if (!match.Success) return false;
        var values = new int[4];
        for (var i = 1; i <= 4; i++)
        {
            if (!match.Groups[i].Success) continue;
            if (!int.TryParse(match.Groups[i].Value, NumberStyles.None, CultureInfo.InvariantCulture, out values[i-1]))
                return false;
            componentCount++;
        }
        version = new Version(values[0], values[1], values[2], values[3]);
        return true;
    }
}

public static class RdpSyncReleaseCheck
{
    private const string Endpoint = "https://api.github.com/repos/Shermanxwz/rdpsync/releases/latest";
    public const string ReleasePage = "https://github.com/Shermanxwz/rdpsync/releases";
    private const int MaximumBytes = 256 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });

    public sealed record Result(string Tag, Version Version, bool IsBreaking)
    {
        public string ReleaseUrl => ReleasePage + "/tag/" + Uri.EscapeDataString(Tag);
    }

    public static Result? ParseStableRelease(byte[] json, Version current, bool currentIsPrerelease = false)
    {
        if (json.Length is 0 or > MaximumBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var release = document.RootElement;
            if (release.ValueKind != JsonValueKind.Object
                || !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                || !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False
                || !release.TryGetProperty("tag_name", out var tagField) || tagField.ValueKind != JsonValueKind.String)
                return null;
            var tag = tagField.GetString();
            var normalizedCurrent = new Version(current.Major, current.Minor, Math.Max(0, current.Build),
                Math.Max(0, current.Revision));
            if (tag == null || !LocalReleaseVersion.TryParse(tag, out var version, out var count)
                || count is < 3 or > 4 || version.CompareTo(normalizedCurrent) < (currentIsPrerelease ? 0 : 1))
                return null;
            return new Result(tag, version, tag.StartsWith("!", StringComparison.Ordinal)
                || tag.EndsWith("!", StringComparison.Ordinal));
        }
        catch (JsonException) { return null; }
    }

    public static async Task<Result?> GetNewerAsync(Version current, bool currentIsPrerelease = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint);
            request.Headers.UserAgent.ParseAdd("RdpSync-release-check/1");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes) return null;
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            int count;
            while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                if (body.Length + count > MaximumBytes) return null;
                body.Write(buffer, 0, count);
            }
            return ParseStableRelease(body.ToArray(), current, currentIsPrerelease);
        }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
        catch (OperationCanceledException) { return null; }
    }

    public static void OpenReleasePage(string raw)
    {
        // Even local UI binding values cannot select a program, asset, or unrelated URL.
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return;
        var prefix = ReleasePage + "/tag/";
        if (!uri.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return;
        var tag = Uri.UnescapeDataString(uri.AbsoluteUri.Substring(prefix.Length));
        if (!LocalReleaseVersion.TryParse(tag, out _, out var count) || count is < 3 or > 4) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }
    }
}
