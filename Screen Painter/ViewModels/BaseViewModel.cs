using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Shared change notification and busy state. IsRefreshing is kept separate from IsBusy because a
/// RefreshView re-runs its command whenever IsRefreshing turns true.
/// </summary>
public abstract class BaseViewModel : INotifyPropertyChanged
{
    private bool _isBusy;
    private bool _isRefreshing;
    private string _title = string.Empty;

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        set => SetProperty(ref _isRefreshing, value);
    }

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(storage, value))
            return false;

        storage = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected async Task RunBusyAsync(Func<Task> operation)
    {
        IsBusy = true;
        try
        {
            await operation();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Runs an operation with IsBusy raised and always cleared. Error handling is left to the
    /// caller because each screen reports failures differently.
    /// </summary>
    protected async Task RunBusyAsync(Func<Task> operation, Func<Exception, Task> onError)
    {
        IsBusy = true;
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            await onError(ex);
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>
/// Async command that awaits its task. MAUI's <c>Command</c> runs async lambdas as async void, so
/// a thrown exception crashes the app; here it is logged and shown as an alert instead.
/// </summary>
public class AsyncCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private bool _isExecuting;

    public AsyncCommand(Func<Task> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = _ => execute();
    }

    public AsyncCommand(Func<object?, Task> execute)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_isExecuting;

    public async void Execute(object? parameter)
    {
        if (_isExecuting)
            return;

        SetExecuting(true);
        try
        {
            await _execute(parameter);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Command Error]: {ex.Message}");
            await ShellHelper.DisplayAlert("Something Went Wrong", ex.Message, "OK");
        }
        finally
        {
            SetExecuting(false);
        }
    }

    /// <summary>
    /// Raises CanExecuteChanged so bound buttons disable while running and can't be double-tapped.
    /// </summary>
    private void SetExecuting(bool isExecuting)
    {
        if (_isExecuting == isExecuting)
            return;

        _isExecuting = isExecuting;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Typed-parameter variant of <see cref="AsyncCommand"/>; a parameter of the wrong type arrives as default.
/// </summary>
public class AsyncCommand<T> : ICommand
{
    private readonly Func<T?, Task> _execute;
    private bool _isExecuting;

    public AsyncCommand(Func<T?, Task> execute)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_isExecuting;

    public async void Execute(object? parameter)
    {
        if (_isExecuting)
            return;

        SetExecuting(true);
        try
        {
            await _execute(parameter is T t ? t : default);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Command Error]: {ex.Message}");
            await ShellHelper.DisplayAlert("Something Went Wrong", ex.Message, "OK");
        }
        finally
        {
            SetExecuting(false);
        }
    }

    private void SetExecuting(bool isExecuting)
    {
        if (_isExecuting == isExecuting)
            return;

        _isExecuting = isExecuting;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
