// SPDX-License-Identifier: GPL-3.0-only
global using NotifyPropertyChangedBase = RdpSync.Platform.LocalObservableObject;

using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;

namespace RdpSync.Platform;

/// <summary>
/// Observable model for the Windows application. Notification subscribers and the
/// suppression switch belong to the object's identity, not to its copied model fields.
/// </summary>
public abstract class LocalObservableObject : INotifyPropertyChanged
{
    // Plain model clones and ProtocolBase.Update cannot copy subscribers or muted state.
    private static readonly ConditionalWeakTable<LocalObservableObject, NotificationState> States = new();

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add
        {
            if (value is not null) States.GetValue(this, static _ => new NotificationState()).PropertyChanged += value;
        }
        remove
        {
            if (value is not null && States.TryGetValue(this, out var state)) state.PropertyChanged -= value;
        }
    }

    public void SetNotifyPropertyChangedEnabled(bool enabled)
    {
        if (enabled)
        {
            if (States.TryGetValue(this, out var state)) state.SetEnabled(true);
        }
        else
        {
            States.GetValue(this, static _ => new NotificationState()).SetEnabled(false);
        }
    }

    public void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
    {
        if (States.TryGetValue(this, out var state)) state.Raise(this, propertyName);
    }

    protected bool SetAndNotifyIfChanged<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    private sealed class NotificationState
    {
        private bool _enabled = true;
        internal event PropertyChangedEventHandler? PropertyChanged;
        internal void SetEnabled(bool enabled) => Volatile.Write(ref _enabled, enabled);
        internal void Raise(LocalObservableObject sender, string? propertyName)
        {
            if (Volatile.Read(ref _enabled))
                PropertyChanged?.Invoke(sender, new PropertyChangedEventArgs(propertyName));
        }
    }
}
