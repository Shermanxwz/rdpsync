// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using _1RM.Service;
using _1RM.Service.Locality;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Scrcpy.Media;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.Ssh;

namespace _1RM.View.Scrcpy;

/// <summary>
/// Central launcher for Windows Scrcpy sessions and standalone Scrcpy file explorer windows,
/// resolving linked RdpSync SSH hosts, DPAPI credentials, host-key trust, TCP direct, and USB bridge.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ScrcpySessionLauncher
{
    public static LocalScrcpyProfiles ProfilesStore { get; } = new();
    public static ScrcpyDeviceCredentials CredentialsStore { get; } = new();

    public static IReadOnlyList<SshProfileWire> LoadAvailableSshProfiles()
    {
        try
        {
            return SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).ReadLocalMetadata();
        }
        catch
        {
            return Array.Empty<SshProfileWire>();
        }
    }

    public static void OpenSessionInTab(Window owner, ScrcpyProfile profile)
    {
        try
        {
            profile.Validate();
            var host = new ScrcpyTabHost(profile, profiles: ProfilesStore);
            var svc = IoC.Get<SessionControlService>();
            svc.OpenCustomHostInTab(host, profile.Name);
            LocalityConnectRecorder.RecordProfile("SCRCPY", profile.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"无法启动远程手机会话：{ex.Message}", "远程手机", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public static async void OpenStandaloneFileExplorer(Window owner, ScrcpyProfile profile)
    {
        var controller = new ScrcpySessionController();
        try
        {
            profile.Validate();
            if (profile.ConnectionMode == ScrcpyConnectionMode.Usb)
            {
                await controller.ConnectUsbAsync(profile, enableVideoDecoder: false, enableAudioPlayer: false);
            }
            else
            {
                var openTransport = BuildTransportFactory(profile);
                await controller.ConnectAsync(profile, openTransport, enableVideoDecoder: false, enableAudioPlayer: false);
            }

            var win = new ScrcpyFileExplorerWindow(controller, profile.Name)
            {
                Owner = owner,
            };
            SessionWindowSizes.AttachStandalone(win, "SCRCPY-FILES", profile.Id);
            win.Closed += (_, _) => controller.Dispose();
            win.Show();
        }
        catch (Exception ex)
        {
            controller.Dispose();
            MessageBox.Show(owner, $"无法打开远程文件管理：{ex.Message}", "远程文件管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public static Func<CancellationToken, Task<IAdbTransport>> BuildTransportFactory(ScrcpyProfile profile)
    {
        if (profile.ConnectionMode == ScrcpyConnectionMode.Tcp)
        {
            return async ct => await TcpAdbTransport.ConnectAsync(profile.EffectiveAdbHost, profile.EffectiveAdbPort, ct: ct).ConfigureAwait(false);
        }

        if (profile.ConnectionMode == ScrcpyConnectionMode.SshTunnel)
        {
            var sshProfiles = LoadAvailableSshProfiles();
            var sshScope = SshProfileSyncCoordinator.LocalOnly(SshSessionWindows.Root).Scope;
            var trust = new SshTrustCoordinator(new SshLocalHostPins());

            return async ct =>
            {
                var resolved = CredentialsStore.ResolveTunnelCredential(
                    profile,
                    findLinkedSshProfile: id => sshProfiles.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)),
                    readLinkedSshSecret: ssh =>
                    {
                        try
                        {
                            var ep = SshEndpoint.Parse(ssh.Host, ssh.Port);
                            var pin = new SshLocalHostPins().Read(ep);
                            if (string.IsNullOrEmpty(pin)) return (null, null, null);
                            var creds = new SshDeviceCredentials(SshSessionWindows.Root, sshScope, ssh);
                            if (!creds.Exists) return (null, null, null);
                            using var login = creds.Load(pin);
                            var keyCopy = login.Key is { Length: > 0 } k ? (byte[])k.Clone() : null;
                            return (login.Password, keyCopy, login.Passphrase);
                        }
                        catch
                        {
                            return (null, null, null);
                        }
                    });

                var endpoint = SshEndpoint.Parse(resolved.Host, resolved.Port);
                var fingerprint = await trust.ResolvePinAsync(endpoint, SshFingerprintDialog.AskMainWindowAsync, ct).ConfigureAwait(false);

                return await SshTunneledAdbTransport.ConnectAsync(
                    sshHost: resolved.Host,
                    sshPort: resolved.Port,
                    sshUsername: resolved.Username,
                    password: resolved.Password,
                    privateKeyBytes: resolved.PrivateKeyBytes,
                    passphrase: resolved.KeyPassphrase,
                    expectedHostFingerprint: fingerprint,
                    remoteAdbHost: profile.EffectiveAdbHost,
                    remoteAdbPort: profile.EffectiveAdbPort,
                    ct: ct).ConfigureAwait(false);
            };
        }

        return _ => throw new InvalidOperationException("USB mode uses ConnectUsbAsync directly.");
    }
}
