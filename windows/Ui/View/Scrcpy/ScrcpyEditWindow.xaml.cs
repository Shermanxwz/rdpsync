// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using _1RM.Service.Scrcpy;
using _1RM.Service.Scrcpy.Adb;
using _1RM.Service.Sync;
using Microsoft.Win32;

namespace _1RM.View.Scrcpy;

[SupportedOSPlatform("windows")]
public partial class ScrcpyEditWindow : Window
{
    private sealed class SshChoice
    {
        public string? ProfileId { get; init; }
        public string Label { get; init; } = string.Empty;
        public SshProfileWire? Profile { get; init; }
        public override string ToString() => Label;
    }

    private readonly ScrcpyProfile _original;
    private readonly bool _isNew;
    private readonly IReadOnlyList<SshProfileWire> _sshProfiles;
    private bool _suppressPresetEvent;
    private string? _suggestedName;
    private string? _selectedPrivateKeyPath;

    public ScrcpyProfile? SavedProfile { get; private set; }
    public string? ManualSshPassword { get; private set; }
    public byte[]? ManualPrivateKeyBytes { get; private set; }
    public string? ManualPrivateKeyPassphrase { get; private set; }

    public ScrcpyEditWindow(
        ScrcpyProfile? existing = null,
        IReadOnlyList<SshProfileWire>? availableSshProfiles = null,
        bool hasSavedPassword = false)
    {
        InitializeComponent();

        _isNew = existing is null;
        _original = existing ?? new ScrcpyProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = string.Empty,
            ConnectionMode = ScrcpyConnectionMode.SshTunnel,
            AdbHost = "127.0.0.1",
            AdbPort = 5555,
            SshPort = 22,
            QualityPreset = ScrcpyQualityPreset.Auto,
            VideoCodec = ScrcpyVideoCodec.H264,
            MaxSize = 1920,
            MaxFps = 60,
            VideoBitRate = 8_000_000,
            AudioEnabled = true,
            AudioCodec = ScrcpyAudioCodec.Opus,
            AudioSource = ScrcpyAudioSource.Output,
            AudioBitRate = 128_000,
            ClipboardAutosync = true,
            StayAwake = true,
        };
        _sshProfiles = availableSshProfiles ?? Array.Empty<SshProfileWire>();

        Title = _isNew ? "新建远程手机" : $"编辑远程手机 · {_original.Name}";
        TxtHeaderTitle.Text = _isNew ? "新建远程手机" : "编辑远程手机";
        if (hasSavedPassword)
            TxtSshPasswordLabel.Text = "SSH 密码（留空保留原密码）";

        PopulateLinkedSshChoices();
        LoadFromProfile(_original);
    }

    private void PopulateLinkedSshChoices()
    {
        CmbLinkedSsh.Items.Clear();
        CmbLinkedSsh.Items.Add(new SshChoice { ProfileId = null, Label = "手动填写 SSH 信息" });
        foreach (var ssh in _sshProfiles)
        {
            CmbLinkedSsh.Items.Add(new SshChoice
            {
                ProfileId = ssh.Id,
                Profile = ssh,
                Label = $"{ssh.Name}  ·  {ssh.Host}:{ssh.Port}",
            });
        }
        if (_isNew && _sshProfiles.Count > 0)
            CmbLinkedSsh.Items.Add(new SshChoice { Label = "请选择 SSH 主机" });
        CmbLinkedSsh.SelectedIndex = 0;
    }

    private void LoadFromProfile(ScrcpyProfile p)
    {
        TxtName.Text = p.Name;
        TxtGroup.Text = p.Group;

        RbModeSsh.IsChecked = p.ConnectionMode == ScrcpyConnectionMode.SshTunnel;
        RbModeTcp.IsChecked = p.ConnectionMode == ScrcpyConnectionMode.Tcp;
        RbModeUsb.IsChecked = p.ConnectionMode == ScrcpyConnectionMode.Usb;

        // Linked SSH selection
        var linkedIdx = 0;
        if (!string.IsNullOrEmpty(p.LinkedSshProfileId))
        {
            for (var i = 1; i < CmbLinkedSsh.Items.Count; i++)
            {
                if (CmbLinkedSsh.Items[i] is SshChoice c &&
                    string.Equals(c.ProfileId, p.LinkedSshProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    linkedIdx = i;
                    break;
                }
            }
        }
        CmbLinkedSsh.SelectedIndex = _isNew && _sshProfiles.Count > 0 ? CmbLinkedSsh.Items.Count - 1 : linkedIdx;

        TxtSshHost.Text = p.SshHost;
        TxtSshPort.Text = p.SshPort.ToString(CultureInfo.InvariantCulture);
        TxtSshUser.Text = p.SshUsername;
        SelectByTag(CmbSshAuth, p.SshAuthMethod.ToWire());

        TxtTunnelAdbHost.Text = p.EffectiveAdbHost;
        TxtTunnelAdbPort.Text = p.EffectiveAdbPort.ToString(CultureInfo.InvariantCulture);
        TxtTcpHost.Text = p.ConnectionMode == ScrcpyConnectionMode.Tcp ? p.EffectiveAdbHost : string.Empty;
        TxtTcpPort.Text = p.EffectiveAdbPort.ToString(CultureInfo.InvariantCulture);
        TxtUsbSerial.Text = p.UsbSerial;

        _suppressPresetEvent = true;
        SelectByTag(CmbVideoSource, p.VideoSource.ToWire());
        SelectByTag(CmbQuality, p.QualityPreset.ToWire());
        SelectByTag(CmbVideoCodec, p.VideoCodec.ToWire());
        TxtMaxSize.Text = p.MaxSize.ToString(CultureInfo.InvariantCulture);
        TxtMaxFps.Text = p.MaxFps.ToString(CultureInfo.InvariantCulture);
        TxtBitRateMbps.Text = (p.VideoBitRate / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
        _suppressPresetEvent = false;

        TxtDisplayId.Text = p.DisplayId.ToString(CultureInfo.InvariantCulture);
        SelectByTag(CmbDisplayMode, p.AdaptiveResolution ? "fit" : p.NewDisplayEnabled ? "virtual" : "mirror");
        TxtNewDisplaySpec.Text = p.NewDisplaySpec ?? string.Empty;

        SelectByTag(CmbCameraFacing, p.CameraFacing.ToWire());
        TxtCameraSize.Text = p.CameraSize ?? string.Empty;
        TxtCameraFps.Text = p.CameraFps?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        ChkCameraHighSpeed.IsChecked = p.CameraHighSpeed;

        ChkAudioEnabled.IsChecked = p.AudioEnabled;
        SelectByTag(CmbAudioSource, p.AudioSource.ToWire());
        SelectByTag(CmbAudioCodec, p.AudioCodec.ToWire());
        TxtAudioBitRateKbps.Text = Math.Max(16, p.AudioBitRate / 1000).ToString(CultureInfo.InvariantCulture);
        ChkAudioDup.IsChecked = p.AudioDup;

        SelectByTag(CmbInputMode, p.InputMode.ToWire());
        SelectByTag(CmbScaleMode, p.DisplayScaleMode.ToWire());
        ChkLocalIme.IsChecked = p.LocalImeTakeover;
        ChkClipboard.IsChecked = p.ClipboardAutosync;
        ChkStayAwake.IsChecked = p.StayAwake;
        ChkTurnScreenOff.IsChecked = p.TurnScreenOff;
        ChkPowerOffOnClose.IsChecked = p.PowerOffOnClose;
        ChkShowTouches.IsChecked = p.ShowTouches;

        UpdateTransportVisibility();
        UpdateLinkedSshVisibility();
        UpdateSshAuthVisibility();
        UpdateVideoSourceVisibility();
        UpdateAudioVisibility();

        SetVideoAdvancedExpanded(false);
        UpdateVideoSummary();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded && PanelSsh is null) return;
        UpdateTransportVisibility();
    }

    private void UpdateTransportVisibility()
    {
        if (PanelSsh is null) return;
        var mode = CurrentMode();
        PanelSsh.Visibility = mode == ScrcpyConnectionMode.SshTunnel ? Visibility.Visible : Visibility.Collapsed;
        PanelTcp.Visibility = mode == ScrcpyConnectionMode.Tcp ? Visibility.Visible : Visibility.Collapsed;
        PanelUsb.Visibility = mode == ScrcpyConnectionMode.Usb ? Visibility.Visible : Visibility.Collapsed;
        TxtTransportSectionTitle.Text = mode switch
        {
            ScrcpyConnectionMode.SshTunnel => "SSH 主机",
            ScrcpyConnectionMode.Tcp => "ADB 直连",
            ScrcpyConnectionMode.Usb => "USB 设备",
            _ => "连接传输设置",
        };
    }

    private void OnLinkedSshChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateLinkedSshVisibility();
        if (!IsLoaded || (!string.IsNullOrWhiteSpace(TxtName.Text) && TxtName.Text != _suggestedName))
            return;
        _suggestedName = (CmbLinkedSsh.SelectedItem as SshChoice)?.Profile?.Name;
        TxtName.Text = _suggestedName ?? string.Empty;
    }

    private void UpdateLinkedSshVisibility()
    {
        if (PanelManualSsh is null) return;
        PanelManualSsh.Visibility = CmbLinkedSsh.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        CmbLinkedSsh.Visibility = _sshProfiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSshAuthChanged(object sender, SelectionChangedEventArgs e) => UpdateSshAuthVisibility();

    private void UpdateSshAuthVisibility()
    {
        if (PanelSshPassword is null) return;
        var isKey = SelectedTag(CmbSshAuth) == "private_key";
        PanelSshPassword.Visibility = isKey ? Visibility.Collapsed : Visibility.Visible;
        PanelSshKey.Visibility = isKey ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPickKeyClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 SSH 私钥文件",
            CheckFileExists = true,
            Multiselect = false,
            AddToRecent = false,
            DereferenceLinks = false,
        };
        if (dlg.ShowDialog(this) == true)
        {
            _selectedPrivateKeyPath = dlg.FileName;
            BtnPickKey.Content = Path.GetFileName(_selectedPrivateKeyPath);
        }
    }

    private async void OnScanUsbClick(object sender, RoutedEventArgs e)
    {
        BtnScanUsb.IsEnabled = false;
        TxtUsbStatus.Visibility = Visibility.Visible;
        TxtUsbStatus.Text = "正在扫描本机 USB ADB 设备…";
        try
        {
            var bridge = new AdbHostBridgeClient();
            var devices = await bridge.ListDevicesAsync();
            if (devices.Count == 0)
            {
                TxtUsbStatus.Text = "未检测到 USB 设备，请确认已开启开发者选项与 USB 调试。";
            }
            else
            {
                var first = devices.FirstOrDefault(d => string.Equals(d.State, "device", StringComparison.OrdinalIgnoreCase)) ?? devices[0];
                TxtUsbSerial.Text = first.Serial;
                TxtUsbStatus.Text = $"检测到 {devices.Count} 台设备，已填入 {first.Serial} ({first.Model ?? first.State})。";
            }
        }
        catch (Exception ex)
        {
            TxtUsbStatus.Text = $"扫描失败：{ex.Message}";
        }
        finally
        {
            BtnScanUsb.IsEnabled = true;
        }
    }

    private void OnToggleVideoAdvancedClick(object sender, RoutedEventArgs e)
    {
        if (PanelVideoAdvanced is null) return;
        SetVideoAdvancedExpanded(PanelVideoAdvanced.Visibility != Visibility.Visible);
    }

    private void SetVideoAdvancedExpanded(bool expanded)
    {
        if (PanelVideoAdvanced is null || BtnToggleVideoAdvanced is null) return;
        PanelVideoAdvanced.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleVideoAdvanced.Content = expanded ? "收起选项 ▴" : "高级选项 ▾";
    }

    private void OnVideoMetaChanged(object sender, SelectionChangedEventArgs e) => UpdateVideoSummary();

    private void UpdateVideoSummary()
    {
        if (TxtVideoSummary is null || TxtVideoModeBadge is null
            || CmbVideoSource is null || CmbQuality is null || CmbVideoCodec is null
            || TxtMaxFps is null || TxtBitRateMbps is null)
            return;
        var isCamera = SelectedTag(CmbVideoSource) == "camera";
        var codecLabel = SelectedTag(CmbVideoCodec) switch
        {
            "h265" => "H.265",
            "av1" => "AV1",
            _ => "H.264",
        };
        var qualityTag = SelectedTag(CmbQuality) ?? "auto";
        var qualityLabel = qualityTag switch
        {
            "auto" => "智能自适应",
            "fast_720p" => "极速 720p",
            "original" => "原画",
            "custom" => "自定义",
            _ => "均衡 1080p",
        };

        if (isCamera)
        {
            var facing = SelectedTag(CmbCameraFacing) switch
            {
                "front" => "前置",
                "external" => "外置",
                _ => "后置",
            };
            TxtVideoModeBadge.Text = "摄像头";
            TxtVideoSummary.Text = $"{facing} · {qualityLabel} · {codecLabel}";
            return;
        }

        TxtVideoModeBadge.Text = qualityLabel;
        var audio = ChkAudioEnabled?.IsChecked == true ? "声音开启" : "静音";
        var fps = TxtMaxFps.Text == "0" ? "不限帧率" : $"{TxtMaxFps.Text} FPS";
        var summary = qualityTag == "auto" ? "自动匹配帧率与码率" :
            $"{codecLabel} · {fps} · {TxtBitRateMbps.Text} Mbps";
        TxtVideoSummary.Text = $"{summary}  ·  {audio}";
    }

    private void OnVideoSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateVideoSourceVisibility();
        UpdateVideoSummary();
    }

    private void UpdateVideoSourceVisibility()
    {
        if (PanelDisplayOptions is null || PanelCameraOptions is null || PanelDisplayId is null ||
            DisplayModeRow is null || PanelDisplaySpec is null) return;
        var isCamera = SelectedTag(CmbVideoSource) == "camera";
        var mode = SelectedTag(CmbDisplayMode);
        if (ChkLocalIme != null) ChkLocalIme.Visibility = isCamera ? Visibility.Collapsed : Visibility.Visible;
        DisplayModeRow.Visibility = isCamera ? Visibility.Collapsed : Visibility.Visible;
        PanelDisplayOptions.Visibility = isCamera || mode != "mirror" ? Visibility.Collapsed : Visibility.Visible;
        PanelDisplayId.Visibility = mode == "mirror" ? Visibility.Visible : Visibility.Collapsed;
        PanelDisplaySpec.Visibility = !isCamera && mode == "virtual" ? Visibility.Visible : Visibility.Collapsed;
        PanelCameraOptions.Visibility = isCamera ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnQualityPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPresetEvent || TxtMaxSize is null) return;
        _suppressPresetEvent = true;
        try
        {
            switch (SelectedTag(CmbQuality))
            {
                case "auto":
                    TxtMaxSize.Text = "1920";
                    TxtMaxFps.Text = "60";
                    TxtBitRateMbps.Text = "8";
                    break;
                case "fast_720p":
                    TxtMaxSize.Text = "1280";
                    TxtMaxFps.Text = "60";
                    TxtBitRateMbps.Text = "4";
                    break;
                case "balanced_1080p":
                    TxtMaxSize.Text = "1920";
                    TxtMaxFps.Text = "60";
                    TxtBitRateMbps.Text = "8";
                    break;
                case "original":
                    TxtMaxSize.Text = "0";
                    TxtMaxFps.Text = "60";
                    TxtBitRateMbps.Text = "16";
                    break;
            }
        }
        finally
        {
            _suppressPresetEvent = false;
        }
        UpdateVideoSummary();
    }

    private void OnCustomVideoParamChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressPresetEvent || !IsLoaded || CmbQuality is null) return;
        if (SelectedTag(CmbQuality) != "custom")
        {
            _suppressPresetEvent = true;
            try
            {
                SelectByTag(CmbQuality, "custom");
            }
            finally
            {
                _suppressPresetEvent = false;
            }
        }
        UpdateVideoSummary();
    }

    private void OnDisplayModeChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateVideoSourceVisibility();
    }

    private void OnAudioChanged(object sender, RoutedEventArgs e) => UpdateAudioVisibility();
    private void OnAudioChanged(object sender, SelectionChangedEventArgs e) => UpdateAudioVisibility();

    private void UpdateAudioVisibility()
    {
        if (PanelAudioDetails is null || ChkAudioDup is null) return;
        UpdateVideoSummary();
        var enabled = ChkAudioEnabled.IsChecked == true;
        PanelAudioDetails.IsEnabled = enabled;
        PanelAudioDetails.Opacity = enabled ? 1.0 : 0.45;
        var isPlayback = SelectedTag(CmbAudioSource) == "playback";
        ChkAudioDup.IsEnabled = enabled && isPlayback;
        if (!isPlayback) ChkAudioDup.IsChecked = false;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        TxtError.Text = string.Empty;
        try
        {
            var mode = CurrentMode();
            var linkedChoice = CmbLinkedSsh.SelectedItem as SshChoice;
            var linkedId = mode == ScrcpyConnectionMode.SshTunnel ? linkedChoice?.ProfileId : null;
            if (mode == ScrcpyConnectionMode.SshTunnel && CmbLinkedSsh.SelectedIndex != 0 && linkedId is null)
            {
                TxtError.Text = "请选择 SSH 主机，或手动填写 SSH 信息。";
                CmbLinkedSsh.Focus();
                return;
            }

            var adbHost = mode switch
            {
                ScrcpyConnectionMode.Tcp => TxtTcpHost.Text.Trim(),
                ScrcpyConnectionMode.SshTunnel => string.IsNullOrWhiteSpace(TxtTunnelAdbHost.Text) ? "127.0.0.1" : TxtTunnelAdbHost.Text.Trim(),
                _ => "127.0.0.1",
            };
            var adbPort = mode switch
            {
                ScrcpyConnectionMode.Tcp => ParseInt(TxtTcpPort.Text, "ADB 端口", 1, 65535),
                ScrcpyConnectionMode.SshTunnel => ParseInt(TxtTunnelAdbPort.Text, "远端 ADB 端口", 1, 65535),
                _ => 5555,
            };

            var sshHost = mode == ScrcpyConnectionMode.SshTunnel && string.IsNullOrEmpty(linkedId)
                ? TxtSshHost.Text.Trim()
                : string.Empty;
            var sshPort = mode == ScrcpyConnectionMode.SshTunnel && string.IsNullOrEmpty(linkedId)
                ? ParseInt(TxtSshPort.Text, "SSH 端口", 1, 65535)
                : 22;
            var sshUser = mode == ScrcpyConnectionMode.SshTunnel && string.IsNullOrEmpty(linkedId)
                ? TxtSshUser.Text.Trim()
                : string.Empty;
            var sshAuth = ScrcpyWireEnums.ParseSshAuthMethod(SelectedTag(CmbSshAuth) ?? "password");

            var maxSize = ParseInt(TxtMaxSize.Text, "最大边长", 0, 8192);
            var maxFps = ParseInt(TxtMaxFps.Text, "帧率上限", 0, 240);
            var bitRateMbps = ParseDouble(TxtBitRateMbps.Text, "视频码率", 0.1, 100.0);
            var videoBitRate = Math.Clamp((int)Math.Round(bitRateMbps * 1_000_000), 100_000, 100_000_000);
            var displayId = ParseInt(TxtDisplayId.Text, "Display ID", 0, 64);
            var audioKbps = ParseInt(TxtAudioBitRateKbps.Text, "音频码率", 16, 1536);

            int? cameraFps = null;
            if (!string.IsNullOrWhiteSpace(TxtCameraFps.Text))
                cameraFps = ParseInt(TxtCameraFps.Text, "摄像头帧率", 1, 480);

            var profile = _original with
            {
                Name = TxtName.Text.Trim(),
                Group = TxtGroup.Text.Trim(),
                ConnectionMode = mode,
                AdbHost = adbHost,
                AdbPort = adbPort,
                RemoteAdbHost = adbHost,
                RemoteAdbPort = adbPort,
                UsbSerial = mode == ScrcpyConnectionMode.Usb ? TxtUsbSerial.Text.Trim() : string.Empty,
                LinkedSshProfileId = linkedId,
                SshHost = sshHost,
                SshPort = sshPort,
                SshUsername = sshUser,
                SshAuthMethod = sshAuth,
                VideoSource = ScrcpyWireEnums.ParseVideoSource(SelectedTag(CmbVideoSource) ?? "display"),
                QualityPreset = ScrcpyWireEnums.ParseQualityPreset(SelectedTag(CmbQuality) ?? "auto"),
                VideoCodec = ScrcpyWireEnums.ParseVideoCodec(SelectedTag(CmbVideoCodec) ?? "h264"),
                MaxSize = maxSize,
                MaxFps = maxFps,
                VideoBitRate = videoBitRate,
                DisplayId = displayId,
                AdaptiveResolution = SelectedTag(CmbDisplayMode) == "fit",
                NewDisplayEnabled = SelectedTag(CmbDisplayMode) == "virtual",
                NewDisplaySpec = !string.IsNullOrWhiteSpace(TxtNewDisplaySpec.Text)
                    ? TxtNewDisplaySpec.Text.Trim()
                    : null,
                CameraFacing = ScrcpyWireEnums.ParseCameraFacing(SelectedTag(CmbCameraFacing) ?? "back"),
                CameraSize = string.IsNullOrWhiteSpace(TxtCameraSize.Text) ? null : TxtCameraSize.Text.Trim(),
                CameraFps = cameraFps,
                CameraHighSpeed = ChkCameraHighSpeed.IsChecked == true,
                AudioEnabled = ChkAudioEnabled.IsChecked == true,
                AudioSource = ScrcpyWireEnums.ParseAudioSource(SelectedTag(CmbAudioSource) ?? "output"),
                AudioCodec = ScrcpyWireEnums.ParseAudioCodec(SelectedTag(CmbAudioCodec) ?? "opus"),
                AudioBitRate = audioKbps * 1000,
                AudioDup = ChkAudioEnabled.IsChecked == true && ChkAudioDup.IsChecked == true,
                InputMode = ScrcpyWireEnums.ParseInputMode(SelectedTag(CmbInputMode) ?? "inject"),
                DisplayScaleMode = ScrcpyWireEnums.ParseDisplayScaleMode(SelectedTag(CmbScaleMode) ?? "fit"),
                LocalImeTakeover = ChkLocalIme.IsChecked == true,
                ClipboardAutosync = ChkClipboard.IsChecked == true,
                StayAwake = ChkStayAwake.IsChecked == true,
                TurnScreenOff = ChkTurnScreenOff.IsChecked == true,
                PowerOffOnClose = ChkPowerOffOnClose.IsChecked == true,
                ShowTouches = ChkShowTouches.IsChecked == true,
            };

            profile.Validate();

            if (mode == ScrcpyConnectionMode.SshTunnel && string.IsNullOrEmpty(linkedId))
            {
                if (sshAuth == ScrcpySshAuthMethod.Password && !string.IsNullOrEmpty(PwdSsh.Password))
                    ManualSshPassword = PwdSsh.Password;
                if (sshAuth == ScrcpySshAuthMethod.PrivateKey && !string.IsNullOrEmpty(_selectedPrivateKeyPath))
                {
                    ManualPrivateKeyBytes = File.ReadAllBytes(_selectedPrivateKeyPath);
                    ManualPrivateKeyPassphrase = string.IsNullOrEmpty(PwdKeyPassphrase.Password) ? null : PwdKeyPassphrase.Password;
                }
            }

            SavedProfile = profile;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            TxtError.Text = ex.Message;
        }
    }

    private ScrcpyConnectionMode CurrentMode()
    {
        if (RbModeTcp?.IsChecked == true) return ScrcpyConnectionMode.Tcp;
        if (RbModeUsb?.IsChecked == true) return ScrcpyConnectionMode.Usb;
        return ScrcpyConnectionMode.SshTunnel;
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string? SelectedTag(ComboBox? combo) =>
        (combo?.SelectedItem as ComboBoxItem)?.Tag as string;

    private static int ParseInt(string text, string label, int min, int max)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) || val < min || val > max)
            throw new FormatException($"{label}必须为 {min}..{max} 之间的整数。");
        return val;
    }

    private static double ParseDouble(string text, string label, double min, double max)
    {
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || val < min || val > max)
            throw new FormatException($"{label}必须为 {min}..{max} 之间的数值。");
        return val;
    }
}
