// SPDX-License-Identifier: GPL-3.0-only
global using RelayCommand = RdpSync.Platform.LocalRelayCommand;

namespace RdpSync.Platform;

public sealed class LocalRelayCommand : System.Windows.Input.ICommand
{
    private readonly System.Action<object?> _execute;
    private readonly System.Predicate<object?>? _canExecute;

    public LocalRelayCommand(System.Action<object?> execute, System.Predicate<object?>? canExecute = null)
    {
        _execute = execute ?? throw new System.ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter = null) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter = null)
    {
        if (CanExecute(parameter))
            _execute(parameter);
    }

    public event System.EventHandler? CanExecuteChanged
    {
        add => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }
}
