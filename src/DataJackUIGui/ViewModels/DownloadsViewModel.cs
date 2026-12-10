using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DataJackUIGui.Services;
using DataJackUIGui.Services.Downloads;

namespace DataJackUIGui.ViewModels;

public partial class DownloadsViewModel : ObservableObject
{
    private readonly DownloadQueue _queue;
    private readonly UnifiedLogService _logs;
    private readonly ToastService _toast;

    [ObservableProperty] private string _selectedSourceFilter = "All";
    [ObservableProperty] private string _selectedLevelFilter = "All";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _autoScroll = true;

    public ICollectionView FilteredLogs { get; }
    public string[] SourceFilters { get; } = ["All", "DataJackUI", "IceBreaker", "Jack-in"];
    public string[] LevelFilters { get; } = ["All", "Info", "Warning", "Error"];

    public int TotalLogCount => _logs.Entries.Count;

    public DownloadsViewModel(DownloadQueue queue, UnifiedLogService logs, ToastService toast)
    {
        _queue = queue;
        _logs = logs;
        _toast = toast;

        FilteredLogs = CollectionViewSource.GetDefaultView(_logs.Entries);
        FilteredLogs.Filter = FilterLogEntry;

        _logs.EntriesChanged += () =>
        {
            OnPropertyChanged(nameof(TotalLogCount));
            FilteredLogs.Refresh();
        };
    }

    public DownloadQueue Queue => _queue;
    public Action<DownloadItem>? RevealItem { get; set; }

    partial void OnSelectedSourceFilterChanged(string value) => FilteredLogs.Refresh();
    partial void OnSelectedLevelFilterChanged(string value) => FilteredLogs.Refresh();
    partial void OnSearchTextChanged(string value) => FilteredLogs.Refresh();

    private bool FilterLogEntry(object obj)
    {
        if (obj is not LogEntry entry) return false;
        if (SelectedSourceFilter != "All" && !string.Equals(entry.SourceLabel, SelectedSourceFilter, StringComparison.OrdinalIgnoreCase))
            return false;
        if (SelectedLevelFilter != "All" && !string.Equals(entry.Level.ToString(), SelectedLevelFilter, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(SearchText) &&
            !entry.Message.Contains(SearchText, StringComparison.OrdinalIgnoreCase) &&
            !entry.SourceLabel.Contains(SearchText, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _logs.Clear();
    }

    [RelayCommand]
    private void CopyLogs()
    {
        try
        {
            var lines = FilteredLogs.Cast<LogEntry>()
                .Select(e => $"[{e.Timestamp}] [{e.SourceLabel}] [{e.LevelLabel}] {e.Message}");
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
            _toast.Show("Logs Copied", "Filtered logs copied to clipboard.");
        }
        catch { }
    }
}
