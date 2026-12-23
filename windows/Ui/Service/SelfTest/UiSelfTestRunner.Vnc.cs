// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using _1RM.Model;
using _1RM.Service.Locality;
using _1RM.Service.Sync;
using _1RM.Service.Vnc;
using _1RM.View;
using _1RM.View.Host;
using _1RM.View.Host.ProtocolHosts;
using _1RM.View.Vnc;
using Newtonsoft.Json.Linq;

namespace _1RM.Service.SelfTest;

public static partial class UiSelfTestRunner
{
    private static async Task<JObject> VerifyVncCardsAsync(MainWindowView window, LocalWebDavTestServer dav,
        SshProfileWire jump, string output)
    {
        var vm = window.Vm;
        var store = VncSessionLauncher.Store;
        var seed = new[]
        {
            new VncProfile { Name = "Display A", Host = "localhost", TargetOs = "macos" },
            new VncProfile { Name = "Touch", Host = "127.0.0.1", Port = 5901, TargetOs = "ios",
                ConnectionMode = "ssh_tunnel", SshProfileId = jump.Id, SortOrder = 1 },
            new VncProfile { Name = "Display B", Host = "localhost", TargetOs = "linux", SortOrder = 2 }
        };
        var secret = Guid.NewGuid().ToString("N");
        var cards = vm.FilteredVncHosts;
        var originalBadge = vm.ServerCountBadgeText;
        var originalBanner = vm.SyncBannerText;
        var originalSsh = vm.FilteredSshHosts.Select(p => p.Profile.Id).ToArray();
        void Order(params int[] wanted)
        {
            var saved = store.Read().Profiles;
            Ensure(saved.Select(p => p.Id).SequenceEqual(wanted.Select(i => seed[i].Id)), "VNC order on disk.");
        }
        async Task Invoke(Button b)
        {
            Ensure(b.IsVisible && b.IsEnabled, "Missing VNC action.");
            ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(b)).Invoke();
            await WaitUiSettledAsync(160);
        }
        Button Action(int index, RelayCommand command) => Visuals.FindVisualChilds<Button>(window.VncCards)
            .Single(b => b.IsVisible && b.Command == command && b.CommandParameter == cards[index]);
        Border Card(int index) => Visuals.FindVisualChilds<Border>(window.VncCards)
            .Single(b => b.Name == "SshCard" && b.DataContext == cards[index]);
        try
        {
            Ensure(store.Read().Profiles.Count == 0, "VNC acceptance needs a fresh data directory.");
            await Invoke(window.BtnFilterVnc);
            Ensure(vm.IsFilterVnc && vm.ShowVncEmptyState && !vm.ShowRdpSection && !vm.IncludeVncPasswords && !vm.HasSyncBanner,
                "VNC should start empty and metadata-only.");
            store.Edit(s => s.Update(seed).Upsert(seed[1], secret));
            vm.RefreshVncHosts();
            await WaitUiSettledAsync(220);
            Ensure(cards.Count == 3 && window.VncCards.IsVisible && !window.SshCards.IsVisible &&
                vm.ServerCountBadgeText != originalBadge && vm.VncFilterLabel == "VNC (3)" &&
                Action(1, vm.CmdConnectVncHost).IsEnabled, "Missing VNC home cards or device counts.");
            Ensure(!cards[0].HasSftp && cards[1].HasSftp && !cards[2].HasSftp &&
                Action(1, vm.CmdOpenSshSftp).IsEnabled && VncTransport.ResolveJump(cards[1].Profile).Host.Id == jump.Id,
                "SFTP must use the tunnel's local SSH identity.");
            using (var tunnel = new VncTabHost(seed[1]))
            {
                Ensure(tunnel.AllowDrop && tunnel.Profile.Tunneled, "Tunneled VNC must accept file drops.");
            }
            CaptureWindowPng(window, Path.Combine(output, "28-vnc-cards.png"));
            await Invoke(window.BtnToggleReorder);
            Ensure(vm.IsReorderMode && window.ReorderBanner.IsVisible && Card(0).AllowDrop &&
                !Action(0, vm.CmdMoveVncPrev).IsEnabled && !Action(2, vm.CmdMoveVncNext).IsEnabled, "VNC sort mode.");
            await Invoke(Action(2, vm.CmdPinVncTop));
            Order(2, 0, 1);
            await Invoke(Action(0, vm.CmdMoveVncNext));
            Order(0, 2, 1);
            await Invoke(Action(1, vm.CmdMoveVncPrev));
            Order(2, 0, 1);
            bool drag = await TryCardPointerDragAsync(window, Card(0), Card(1));
            if (!drag) vm.DropVncHost(cards[0], cards[1], false);
            await WaitUiSettledAsync(160);
            Order(0, 2, 1);
            vm.MainFilterString = "Display";
            await WaitUiSettledAsync(350);
            Ensure(cards.Count == 2, "VNC search.");
            await Invoke(Action(1, vm.CmdPinVncTop));
            Order(2, 0, 1);
            await Invoke(window.BtnFinishReorder);
            vm.MainFilterString = "";
            await WaitUiSettledAsync(350);
            Ensure(!vm.IsReorderMode && !Card(0).AllowDrop, "VNC sort mode did not finish.");

            var tab = new VncProtocolAdapter(seed[1]);
            var edit = tab.GetActions(true).Single(a => a.ActionName == IoC.Translate("Edit"));
            foreach (bool save in new[] { true, false })
            {
                bool correct = false;
                _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    var dialog = Application.Current.Windows.OfType<VncEditWindow>().SingleOrDefault();
                    if (dialog == null) return;
                    try
                    {
                        correct = dialog.DeviceName.Text == (save ? "Touch" : "Touch panel") && dialog.Jump.SelectedIndex >= 0 &&
                            dialog.Secret.Password.Length == 0 && !dialog.Endpoint.IsEnabled && dialog.Tunnel.IsChecked == true;
                        dialog.DeviceName.Text = save ? "Touch panel" : "Discard";
                        if (save)
                        {
                            CaptureWindowPng(dialog, Path.Combine(output, "29-vnc-editor.png"));
                            dialog.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                    }
                    finally { if (dialog.IsVisible) dialog.Close(); }
                }));
                edit.Run();
                var state = store.Read();
                var row = state.Profiles.Single(r => r.Id == seed[1].Id);
                Ensure(correct && row.Name == "Touch panel" && row.SshProfileId == jump.Id && state.Passwords[row.Id] == secret,
                    "VNC tab editor lost a setting, credential or SSH association.");
            }

            const string dir = "/dav/rdpsync/";
            var other = new[] { "rdpsync_profiles.json", "rdpsync_ssh_profiles.json", "rdpsync_scrcpy_profiles.json" };
            var original = other.Select(f => dav.ReadFile(dir + f)).ToArray();
            var result = await vm.RunWebDavSyncAsync(SyncDirection.Upload);
            var json = dav.ReadFile(dir + VncProfileCodec.FileName);
            Ensure(result?.TotalCount == 3 && json == VncProfileCodec.Encode(store.Read().Profiles) && !json.Contains(secret)
                && dav.ReadFile(dir + VncDeviceDocument.FileName).Length == 0 &&
                original.SequenceEqual(other.Select(f => dav.ReadFile(dir + f))), "VNC WebDAV file isolation.");
            vm.IncludeVncPasswords = true;
            await Invoke(window.BtnFilterSsh);
            Ensure(!vm.IncludeVncPasswords && vm.SyncBannerText == originalBanner &&
                originalSsh.SequenceEqual(vm.FilteredSshHosts.Select(p => p.Profile.Id)),
                "VNC sync consent or sort order leaked into SSH.");
            return new JObject { ["step"] = "vnc-cards", ["ok"] = true, ["isolatedUpload"] = true,
                ["saveAndCancel"] = true, ["filteredPin"] = true, ["sftpLinked"] = true, ["pointerDrag"] = drag ? "moved" : "drop-handler-only" };
        }
        finally
        {
            vm.MainFilterString = "";
            store.Edit(state => state.Update(state.Profiles.Where(r => seed.All(p => p.Id != r.Id)).ToArray()));
            vm.RefreshVncHosts();
            vm.SelectedProtocolTab = "SSH";
        }
    }

    // A desktop-sized real socket exercises the WPF back buffer, rotation, tab switching and input.
    // Full protocol conformance is checked independently by VncProtocolLoopbackTests.
    private static void DesktopPeer(TcpClient socket, TaskCompletionSource received,
        Task disconnect, CancellationToken ct)
    {
        using var connection = socket;
        using var close = ct.Register(connection.Dispose);
        connection.ReceiveTimeout = 12_000;
        connection.NoDelay = true;
        using var stream = connection.GetStream();
        var wire = new RfbWire(stream);
        stream.Write("RFB 003.008\n"u8);
        Ensure(wire.Bytes(12).AsSpan().SequenceEqual("RFB 003.008\n"u8), "RFB version.");
        wire.Put16(257);
        Ensure(wire.Byte() == 1, "RFB loopback security.");
        wire.Put32(0);
        Ensure(wire.Byte() == 1, "RFB shared flag.");
        wire.Put16(256); wire.Put16(144);
        stream.Write(new byte[20]);
        wire.Bytes(22);
        int[] Encodings() => Enumerable.Range(0, wire.U16()).Select(_ => wire.I32()).ToArray();
        var initial = Encodings();
        Ensure(initial.Contains(-239) && initial.Contains(-308), "Cursor and desktop size negotiation.");
        Ensure(wire.U16() == 0x300, "First RFB request must be non-incremental.");
        wire.Bytes(8);
        wire.Put32(3);
        wire.Put32(0); wire.Put16(144); wire.Put16(256); wire.Put32(-308);
        wire.Put32(1 << 24); wire.Put32(1); wire.Put32(0); wire.Put16(144); wire.Put16(256); wire.Put32(0);
        wire.Put32(0); wire.Put16(144); wire.Put16(256); wire.Put32(0);
        var image = new byte[144 * 256 * 4];
        for (int y = 0; y < 256; ++y)
            for (int x = 0; x < 144; ++x)
            {
                int offset = (y * 144 + x) * 4;
                image[offset] = (byte)(40 + x);
                image[offset + 1] = (byte)y;
                image[offset + 2] = (byte)(25 + (x / 24 * 26));
            }
        stream.Write(image);
        wire.Put16(1); wire.Put16(0); wire.Put16(2); wire.Put16(2); wire.Put32(-239);
        stream.Write(new byte[] { 1, 2, 3, 0, 4, 5, 6, 0, 7, 8, 9, 0, 10, 11, 12, 0, 0x80, 0x40 });
        Ensure(wire.U16() == 0x300 && wire.I32() == 0 && wire.U16() == 144 && wire.U16() == 256, "Rotation request.");
        int[] expected = [0x01004e2d, 0x01004e2d, 0xffe3, 0xffe9, 0xffff, 0xffff, 0xffe9, 0xffe3];
        int n = 0;
        bool resized = false, high = false;
        int updates = 0;
        while (n < expected.Length || updates < 2 || !resized || !high)
        {
            int type = wire.Byte();
            if (type == 5) { wire.Bytes(5); continue; }
            if (type == 251)
            {
                Ensure(!resized && wire.Byte() == 0, "Repeated viewport request.");
                int w = wire.U16(), h = wire.U16();
                Ensure(w is >= 320 and <= 4096 && h is >= 320 and <= 4096 && w % 2 == 0 && h % 2 == 0 &&
                    wire.U16() == 256 && wire.I32() == 1 && wire.I32() == 0 &&
                    wire.U16() == w && wire.U16() == h && wire.I32() == 0, "Viewport request bounds or screen ID.");
                resized = true;
                wire.Put32(1); wire.Put16(1); wire.Put16(1); wire.Put16(w); wire.Put16(h); wire.Put32(-308); wire.Put32(0);
                continue;
            }
            if (type == 3)
            {
                Ensure((resized || high) && wire.Byte() == 1 && wire.I32() == 0 && wire.U16() == 144 && wire.U16() == 256,
                    "A refusal must preserve the frame.");
                ++updates;
                continue;
            }
            if (type == 2)
            {
                Ensure(wire.Byte() == 0, "Invalid live quality header.");
                var hints = Encodings();
                Ensure(hints.Contains(-24) && hints.Contains(-253) && hints.Contains(-239), "Live quality hints.");
                high = true;
                wire.Put32(0);
                continue;
            }
            Ensure(type == 4 && wire.Byte() == (n is 0 or 2 or 3 or 4 ? 1 : 0) &&
                wire.U16() == 0 && wire.I32() == expected[n], $"Unexpected VNC input event {n}.");
            n++;
        }
        received.TrySetResult();
        disconnect.Wait(ct);
        while (stream.DataAvailable)
        {
            Ensure(wire.Byte() == 5, "Unexpected message after remote resize rejection.");
            wire.Bytes(5);
        }
    }

    private static async Task VerifyVncWindowAsync(string output, JObject report, Func<TabWindowView, int, int, Task> resize,
        Action<TabWindowView, double, double> check, Action<TabWindowView> checkHeader)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = stop.Token;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () =>
        {
            try { DesktopPeer(await listener.AcceptTcpClientAsync(ct), received, disconnect.Task, ct); }
            catch (Exception ex) { received.TrySetException(ex); throw; }
        }, ct);
        var p = new VncProfile { Name = "VNC · Portrait display", Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port };
        var b = p with { Name = "VNC · Second display", Id = Guid.NewGuid().ToString("D") };
        using var first = new VncTabHost(p);
        using var second = new VncTabHost(b);
        var win = new TabWindowView(first.ProtocolServer);
        var model = win.GetViewModel();
        try
        {
            win.Show();
            win.Activate();
            var tab = new TabItemViewModel(first, p.Name);
            model.AddItem(tab);
            first.Conn();
            for (int i = 0; i < 80 && first.Diagnostics == null && !peer.IsCompleted; ++i)
                await WaitUiSettledAsync(100);
            if (peer.IsCompleted) await peer;
            Ensure(first.Status == ProtocolHostStatus.Connected && first.Diagnostics is { Width: 144, Height: 256 } &&
                first.Frame?.Format == PixelFormats.Bgra32, "Native VNC frame missing.");
            var pixel = new byte[4];
            first.Frame!.CopyPixels(new Int32Rect(20, 72, 1, 1), pixel, 4, 0);
            Ensure(pixel.SequenceEqual(new byte[] { 60, 72, 25, 255 }), "Incorrect VNC back buffer.");
            first.FocusOnMe();
            await WaitUiSettledAsync(120);
            var editor = Visuals.FindVisualChilds<TextBox>(first).Single(t => !t.IsUndoEnabled);
            Ensure(InputMethod.GetIsInputMethodEnabled(editor) && editor.IsKeyboardFocused, "VNC TSF input target missing.");
            var commit = new TextComposition(InputManager.Current, editor, "中");
            editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, commit)
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
            first.SendCtrlAltDel();
            var pointer = Visuals.FindVisualChilds<Image>(first).Single(i => !i.IsHitTestVisible &&
                i.Source is System.Windows.Media.Imaging.BitmapSource { PixelWidth: 2, PixelHeight: 2 });
            var pointerBytes = new byte[16];
            ((System.Windows.Media.Imaging.BitmapSource)pointer.Source).CopyPixels(pointerBytes, 8, 0);
            Ensure(pointerBytes.SequenceEqual(new byte[] { 1, 2, 3, 255, 0, 0, 0, 0, 0, 0, 0, 0, 10, 11, 12, 255 }),
                "Wrong WPF cursor pixels or alpha.");
            var display = Visuals.FindVisualChilds<Button>(first).Single(btn =>
                System.Windows.Automation.AutomationProperties.GetName(btn) == "画质与分辨率");
            display.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitUiSettledAsync(100);
            var menu = display.ContextMenu!;
            var high = menu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == "高清");
            high.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 20 && first.Diagnostics is not { Tier: VncTier.High, Resize: VncResize.Refused }; i++)
                await WaitUiSettledAsync(70);
            Ensure(!first.AllowDrop && first.Diagnostics is { Tier: VncTier.High, Resize: VncResize.Refused } &&
                display.ToolTip?.ToString()?.Contains("高清") == true, "Quality or viewport feedback missing.");
            await resize(win, 388, 572);
            check(win, 388, 572);
            checkHeader(win);
            CaptureWindowPng(win, Path.Combine(output, "30-vnc-native.png"));
            model.CmdGoMaximize.Execute(null);
            await WaitUiSettledAsync(150);
            var key = SessionWindowSizes.Key(first.ProtocolServer);
            Ensure(key != null && new LocalityService().SessionMaximized(key), "VNC maximize did not persist.");
            var other = new TabItemViewModel(second, b.Name);
            model.AddItem(other);
            await WaitUiSettledAsync(160);
            Ensure(win.WindowState == WindowState.Normal, "VNC maximize leaked to another tab.");
            await resize(win, 624, 422);
            model.SelectedItem = tab;
            await WaitUiSettledAsync(170);
            Ensure(win.WindowState == WindowState.Maximized, "VNC tab did not restore maximization.");
            model.CmdGoMaximize.Execute(null);
            await WaitUiSettledAsync(200);
            check(win, 388, 572);
            checkHeader(win);
            var switcher = Visuals.FindVisualChilds<Button>(win.TabablzControl)
                .Single(b => b.IsVisible && b.Command == model.CmdOpenTabList);
            Ensure(switcher.ActualWidth > 0 && switcher.IsEnabled, "Narrow VNC switcher is inaccessible.");
            model.SelectedItem = other;
            await WaitUiSettledAsync(160);
            check(win, 624, 422);
            model.SelectedItem = tab;
            await WaitUiSettledAsync(160);
            check(win, 388, 572);
            checkHeader(win);
            Ensure(first.Status == ProtocolHostStatus.Connected &&
                new LocalityService().SessionWindowSize(key, new Size(1920, 1080), false) == new Size(388, 572),
                "VNC session did not survive narrow tab switching.");
            // The actual file browser opens a separate verified connection only on Conn().
            var jump = new SshProfileWire(Guid.NewGuid().ToString("D"), "Files", "localhost", 22, "fixture", "", [], "", "", 0);
            using var files = new NativeSftpTabHost(jump, _ => throw new InvalidOperationException());
            var fileTab = new TabItemViewModel(files, files.ProtocolServer.DisplayName);
            model.AddItem(fileTab, first.ConnectionId);
            Ensure(model.Items.IndexOf(fileTab) == model.Items.IndexOf(tab) + 1 && model.SelectedItem == fileTab &&
                first.Status == ProtocolHostStatus.Connected, "SFTP tab must open alongside the live desktop.");
            model.SelectedItem = tab;
            model.Items.Remove(fileTab);
            await WaitUiSettledAsync(150);
            disconnect.TrySetResult();
            await peer;
            for (int i = 0; i < 40 && first.Status == ProtocolHostStatus.Connected; i++) await Task.Delay(20);
            Ensure(first.Status == ProtocolHostStatus.WaitingForReconnect && first.Frame != null, "Missing VNC retry card.");
            await WaitUiSettledAsync(70);
            var cancel = Visuals.FindVisualChilds<Button>(first).Single(btn => btn.Content?.ToString() == "取消");
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Ensure(first.Status == ProtocolHostStatus.Disconnected, "Cancel did not stop auto reconnect.");
            report["vncCursor"] = true;
            report["vncLiveDisplay"] = true;
            report["vncReconnect"] = true;
            report["vncSftpTab"] = true;
            report["vncNative"] = true;
            report["vncIme"] = true;
            report["vncWindowRestore"] = true;
        }
        finally
        {
            disconnect.TrySetResult();
            stop.Cancel();
            model.Items.Clear();
            win.Close();
            if (received.Task.IsCompletedSuccessfully) await peer;
        }
    }
}
