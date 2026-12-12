// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.View.Host.ProtocolHosts;

internal enum SshTerminalResourceType { Document, Script, Style, Other }

/// <summary>Single-page, fail-closed browser authority. Instantiate per renderer; use only on its UI dispatcher.</summary>
internal sealed class SshTerminalBrowserPolicy
{
    private enum Phase { BeforeNavigation, Loading, Ready, Closed }
    private Phase _phase;
    private ulong _navigation;

    internal bool TryStart(string? url, ulong navigationId, bool isRedirect, bool isMainFrame)
    {
        if (_phase != Phase.BeforeNavigation || !isMainFrame || isRedirect ||
            !SshTerminalWebBridge.IsMainPage(url)) return false;
        _navigation = navigationId;
        _phase = Phase.Loading;
        return true;
    }

    internal bool TryComplete(string? url, ulong navigationId, bool success)
    {
        if (_phase != Phase.Loading || navigationId != _navigation) return false;
        if (!success || !SshTerminalWebBridge.IsMainPage(url))
        {
            Close();
            return false;
        }
        _phase = Phase.Ready;
        return true;
    }

    internal bool MainDocumentCanMessage(string? reportedSource, string? currentSource) =>
        _phase == Phase.Ready && SshTerminalWebBridge.IsMainPage(reportedSource)
        && SshTerminalWebBridge.IsMainPage(currentSource);

    internal bool CanResolve(string? url, string method, SshTerminalResourceType context, bool documentSource)
    {
        if (_phase != Phase.Loading || !documentSource ||
            !SshTerminalWebBridge.IsPackagedResource(url, method)) return false;
        return context switch
        {
            SshTerminalResourceType.Document => SshTerminalWebBridge.IsMainPage(url),
            SshTerminalResourceType.Script => url is "https://rdpsync-terminal.invalid/v1/terminal.js"
                or "https://rdpsync-terminal.invalid/v1/xterm.js",
            SshTerminalResourceType.Style => url == "https://rdpsync-terminal.invalid/v1/xterm.css",
            _ => false,
        };
    }

    internal void Close() => _phase = Phase.Closed;
}
