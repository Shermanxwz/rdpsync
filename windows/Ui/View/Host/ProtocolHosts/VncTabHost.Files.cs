// SPDX-License-Identifier: GPL-3.0-only
using System.Windows;
using _1RM.Service;
using _1RM.View.Vnc;

namespace _1RM.View.Host.ProtocolHosts;

public sealed partial class VncTabHost
{
    private void EnableFiles()
    {
        if (!Profile.Tunneled) return;
        AllowDrop = true;
        PreviewDragOver += (_, e) => InspectDrop(e);
        PreviewDrop += (_, e) =>
        {
            InspectDrop(e);
            // A drop opens the verified manager only. Never enumerate paths, fetch data or upload from this event.
            if (e.Effects == DragDropEffects.Copy) Dispatcher.InvokeAsync(OpenFiles);
        };
    }

    private static void InspectDrop(DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop, false)
            ? e.AllowedEffects & DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OpenFiles()
    {
        if (_disposed || !Profile.Tunneled) return;
        if (ParentWindow is FullScreenWindowView)
            IoC.Get<SessionControlService>().MoveSessionToTabWindow(ConnectionId);
        if (ParentWindow is not TabWindowView tab) return;
        ReleaseInput();
        var error = VncSessionLauncher.OpenFiles(tab, Profile, tab.Token, ConnectionId);
        if (error != null) MessageBox.Show(tab, error, "SFTP", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
