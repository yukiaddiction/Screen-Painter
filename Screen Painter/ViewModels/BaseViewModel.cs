using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Screen_Painter.ViewModels;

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

    /// <summary>
    /// Owns the pull-to-refresh spinner only. A <c>RefreshView</c> runs its command whenever its
    /// IsRefreshing binding turns true, so binding it to <see cref="IsBusy"/> meant every unrelated
    /// operation that set IsBusy reloaded the whole list underneath itself.
    /// </summary>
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
    /// Runs one user-initiated operation with the busy flag raised. Every view model repeated the
    /// same <c>IsBusy = true; try … catch … finally IsBusy = false</c> block, and a missing finally
    /// left the screen permanently busy. The error policy stays at the call site because each
    /// operation reports differently (dialog, status line, debug log).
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
/// Async command that observes the returned Task. MAUI's built-in <see cref="Command"/>
/// treats <c>async () => await ...</c> as <c>async void</c> and does NOT observe the task,
/// so any exception inside the handler becomes an unhandled async exception that crashes
/// the app. This command awaits the task, logs failures, and surfaces a user alert.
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
    /// Publishes the running state to bound controls. Without this the button's CanExecute was
    /// only re-queried after some unrelated property changed, so a command that was executing
    /// still looked tappable and could be tapped again.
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
/// Parameterized variant of <see cref="AsyncCommand"/> that strongly types the command
/// parameter (e.g. the item tapped in a list). Exceptions are caught, logged, and shown
/// to the user instead of crashing the app.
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

    /// <summary>
    /// Publishes the running state to bound controls; see <see cref="AsyncCommand"/>.
    /// </summary>
    private void SetExecuting(bool isExecuting)
    {
        if (_isExecuting == isExecuting)
            return;

        _isExecuting = isExecuting;
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
