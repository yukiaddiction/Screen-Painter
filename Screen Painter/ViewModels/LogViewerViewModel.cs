using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Screen_Painter.Services.Logging;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Pages the log from the end: opens on the newest lines and prepends older pages on demand, so a
/// large log never has to be read or rendered all at once.
/// </summary>
public class LogViewerViewModel : BaseViewModel
{
    private const int PageSize = 500;

    private readonly LogService _logService;
    private bool _shouldShowOlder;

    public ObservableCollection<string> Lines { get; } = new();

    public bool ShouldShowOlder
    {
        get => _shouldShowOlder;
        set => SetProperty(ref _shouldShowOlder, value);
    }

    public string OlderLinesLabel => $"Load {PageSize} older lines";

    public ICommand CopyCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LoadOlderCommand { get; }
    public ICommand OpenFileCommand { get; }

    public LogViewerViewModel(LogService logService)
    {
        _logService = logService;
        Title = "Application Logs";

        CopyCommand = new AsyncCommand(async () => await CopyAsync());
        RefreshCommand = new AsyncCommand(async () => await RefreshAsync());
        LoadOlderCommand = new AsyncCommand(async () => await LoadOlderAsync());
        OpenFileCommand = new AsyncCommand(async () => await _logService.OpenLogFileAsync());
    }

    /// <summary>
    /// Reloads the newest lines, keeping as many as are already shown so a refresh doesn't undo paging.
    /// </summary>
    public async Task LoadTailAsync()
    {
        await RunBusyAsync(async () =>
        {
            int take = Math.Max(PageSize, Lines.Count);
            var (lines, hasOlder) = await ReadPageAsync(take, 0);

            Lines.Clear();
            foreach (var line in lines)
                Lines.Add(line);

            ShouldShowOlder = hasOlder;
        });
    }

    private async Task LoadOlderAsync()
    {
        if (IsBusy)
            return;

        await RunBusyAsync(async () =>
        {
            var (older, hasOlder) = await ReadPageAsync(PageSize, Lines.Count);

            for (int i = older.Count - 1; i >= 0; i--)
                Lines.Insert(0, older[i]);

            ShouldShowOlder = hasOlder;
        });
    }

    private async Task RefreshAsync()
    {
        if (IsBusy)
            return;

        await LoadTailAsync();
    }

    /// <summary>
    /// Reads one page plus a probe line; the probe only reveals whether older lines exist and is dropped.
    /// </summary>
    private async Task<(List<string> Lines, bool HasOlder)> ReadPageAsync(int take, int skipFromEnd)
    {
        var probe = await _logService.ReadTailLinesAsync(take + 1, skipFromEnd);
        bool hasOlder = probe.Count > take;
        if (hasOlder)
            probe.RemoveAt(0);

        return (probe, hasOlder);
    }

    private async Task CopyAsync()
    {
        await _logService.CopyLogsToClipboardAsync();
        await ShellHelper.DisplayAlert("Copied", "Log content copied to clipboard.", "OK");
    }
}
