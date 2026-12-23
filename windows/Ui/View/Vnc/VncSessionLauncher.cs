// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using _1RM.Model.Protocol;
using _1RM.Service;
using _1RM.Service.Locality;
using _1RM.Service.Vnc;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.Ssh;

namespace _1RM.View.Vnc;

internal static class VncSessionLauncher
{
    internal static string Root => Path.Combine(AppPathHelper.Instance.BaseDirPathForLocality, "Vnc");
    internal static LocalVncProfiles Store => new(Root);

    // Old database cards remain local. Never copy legacy credentials into the portable catalog.
    internal static VncProfile FromLegacy(VNC source)
    {
        var row = new VncProfile
        {
            Name = string.IsNullOrWhiteSpace(source.DisplayName) ? source.Address : source.DisplayName,
            Host = source.Address.Trim(),
            Port = int.TryParse(source.Port, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : 0,
            Username = source.UserName ?? "",
            ScaleMode = source.VncWindowResizeMode == VNC.EVncWindowResizeMode.Fixed ? "original" : "fit",
        };
        var digest = VncState.Digest($"legacy\0{source.Id}\0{row.Binding}");
        return row with { Id = new Guid(Convert.FromHexString(digest)[..16]).ToString("D") };
    }

    internal static VncTabHost CreateLegacyHost(VNC source)
    {
        var row = FromLegacy(source);
        row.Validate();
        var copy = (VNC)source.Clone();
        copy.DecryptToConnectLevel();
        return new VncTabHost(row, string.IsNullOrEmpty(copy.Password) ? null : copy.Password, source);
    }

    internal static string? OpenFiles(Window owner, VncProfile profile, string tabToken = "", string? after = null)
    {
        try
        {
            var (jump, credentials) = VncTransport.ResolveJump(profile);
            SshSessionWindows.Open(owner, jump, credentials, listing: true, tabToken: tabToken, afterConnectionId: after);
            return null;
        }
        catch (InvalidDataException) { return "找不到关联的 SSH 主机，请先同步 SSH 列表。"; }
        catch (Exception) { return "无法读取 SSH 主机，请检查本地 SSH 配置。"; }
    }

    internal static string Open(Window owner, VncProfile row, VNC? legacy = null, string tab = "")
    {
        try
        {
            row.Validate();
            VncTabHost host;
            if (legacy != null) host = CreateLegacyHost(legacy);
            else
            {
                // Resolve the same immutable endpoint from the current snapshot before using its password.
                var state = Store.Read();
                var current = state.Profiles.SingleOrDefault(p => p.Id == row.Id);
                if (current == null || current.Binding != row.Binding) throw VncState.Conflict();
                host = new VncTabHost(current, state.Passwords.GetValueOrDefault(current.Id));
            }
            var token = IoC.Get<SessionControlService>().OpenCustomHostInTab(host, host.Profile.Name, tab);
            if (!string.IsNullOrEmpty(token)) LocalityConnectRecorder.RecordProfile("VNC", row.Id);
            return token;
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "无法启动 VNC", MessageBoxButton.OK, MessageBoxImage.Warning);
            return "";
        }
    }
}
