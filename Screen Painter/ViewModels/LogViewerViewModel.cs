using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Screen_Painter.Services.Logging;

namespace Screen_Painter.ViewModels;

public class LogViewerViewModel : BaseViewModel
{
    /// <summary>
    /// Lines read per page. The viewer opens on the newest page and pulls older ones on demand;
    /// the whole log used to be rendered inside a single Label, which is what made opening it slow.
    /// </summary>
    private const int PageSize = 500;

    private readonly LogService _logService;
    private bool _shouldShowOlder;

    /// <summary>
    /// The visible window of the log, oldest first. A CollectionView virtualises it, so only the
    /// rows on screen are ever created however many pages have been loaded.
    /// </summary>
    public ObservableCollection<string> Lines { get; } = new();

    /// <summary>Hides the paging button once the oldest line on disk is on screen.</summary>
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

    /// <summary>Loads the newest page. Called when the page appears and by the refresh command.</summary>
    public async Task LoadTailAsync()
    {
        IsBusy = true;
        try
        {
            // Refresh keeps the window the user has already paged open, so a refresh does not undo
            // the paging; the first load still starts at one page.
            int take = Math.Max(PageSize, Lines.Count);
            var (lines, hasOlder) = await ReadPageAsync(take, 0);

            Lines.Clear();
            foreach (var line in lines)
                Lines.Add(line);

            ShouldShowOlder = hasOlder;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadOlderAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        try
        {
            var (older, hasOlder) = await ReadPageAsync(PageSize, Lines.Count);

            // Older lines go in front: the window stays chronological however many pages are open.
            for (int i = older.Count - 1; i >= 0; i--)
                Lines.Insert(0, older[i]);

            ShouldShowOlder = hasOlder;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshAsync()
    {
        if (IsBusy)
            return;

        await LoadTailAsync();
    }

    /// <summary>
    /// Reads one page and says whether an older one exists. One extra line is requested and then
    /// dropped: a page that is exactly full otherwise looks like the end of the log.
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
