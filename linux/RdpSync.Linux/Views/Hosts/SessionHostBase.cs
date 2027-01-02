// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using Avalonia.Controls;
using RdpSync.Linux.Core.Ssh;

namespace RdpSync.Linux.Views.Hosts;

public enum SessionConnectionState
{
    Idle,
    Connecting,
    Connected,
    Reconnecting,
    Faulted,
    Closed,
}

/// <summary>
/// Common base class for all tabbed protocol hosts (VNC, SSH, SFTP, and M3/M4 Scrcpy & FreeRDP).
/// </summary>
public abstract class SessionHostBase : UserControl, IDisposable
{
    private string _tabTitle = "会话";
    private string _statusText = "准备就绪";
    private SessionConnectionState _connectionState = SessionConnectionState.Idle;

    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public abstract string ProtocolBadge { get; }

    public string TabTitle
    {
        get => _tabTitle;
        protected set
        {
            if (!string.Equals(_tabTitle, value, StringComparison.Ordinal))
            {
                _tabTitle = value;
                MetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        protected set
        {
            if (!string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                _statusText = value;
                MetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public SessionConnectionState ConnectionState
    {
        get => _connectionState;
        protected set
        {
            if (_connectionState != value)
            {
                _connectionState = value;
                MetadataChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsSessionActive =>
        _connectionState is SessionConnectionState.Connecting
            or SessionConnectionState.Connected
            or SessionConnectionState.Reconnecting;

    public Action? RequestToggleFullscreen { get; set; }
    public Action<SshProfileWire>? RequestOpenSftpTab { get; set; }
    public Func<SshHostKeyChallenge, System.Threading.CancellationToken, System.Threading.Tasks.Task<string?>>? HostKeyReviewer { get; set; }

    public event EventHandler? MetadataChanged;

    public abstract void StartSession();
    public abstract void ReconnectSession();
    public abstract void CloseSession();
    public virtual void FocusSessionSurface() => Focus();
    public virtual Action? GetSendCtrlAltDelAction() => null;
    public virtual IReadOnlyList<(string Label, Action Action)> GetExtraOrbActions() => Array.Empty<(string, Action)>();

    public virtual void Dispose() => CloseSession();
}
