using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlowProxy.Core.Data;
using FlowProxy.Core.Events;
using FlowProxy.Core.Models;

namespace FlowProxy.App.ViewModels;

/// <summary>
/// Single log entry displayed in the Logs view.
/// </summary>
public sealed record LogEntryItem(DateTimeOffset Timestamp, string Level, string Message);

/// <summary>
/// ViewModel for live structured log viewing, filtering, and one-click clipboard copy.
/// </summary>
public sealed partial class LogsViewModel : ObservableObject
{
    private readonly Db _db;

    [ObservableProperty]
    private string _levelFilter = "همه";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>Live log entries.</summary>
    public ObservableCollection<LogEntryItem> Entries { get; } = [];

    /// <summary>Level filter options.</summary>
    public IReadOnlyList<string> LevelChoices { get; } = ["همه", "Information", "Warning", "Error"];

    /// <summary>Initializes a new <see cref="LogsViewModel"/>.</summary>
    public LogsViewModel(Db db, EventBus eventBus)
    {
        _db = db;
        eventBus.Subscribe<LogMessageEvent>(ev =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (LevelFilter == "همه" || ev.Level.Equals(LevelFilter, StringComparison.OrdinalIgnoreCase))
                {
                    Entries.Insert(0, new LogEntryItem(ev.Timestamp, ev.Level, ev.Message));
                    if (Entries.Count > 1500)
                    {
                        Entries.RemoveAt(Entries.Count - 1);
                    }
                }
            });
        });
    }

    /// <summary>Copies all live logs and the latest run results to the clipboard for easy sharing.</summary>
    [RelayCommand]
    public async Task CopyAllLogsAsync()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== FLOWPROXY LIVE LOGS ===");
        foreach (LogEntryItem entry in Entries.Take(300).Reverse())
        {
            sb.AppendLine($"[{entry.Timestamp:HH:mm:ss.fff}] [{entry.Level}] {entry.Message}");
        }

        sb.AppendLine();
        sb.AppendLine("=== RECENT RUN RESULTS ===");
        try
        {
            List<RunResult> recent = await _db.GetResultsAsync(null, 30);
            foreach (RunResult r in recent)
            {
                sb.AppendLine($"Run={r.RunId} | Proxy={r.ProxyUri} | Stage={r.StageReached} | Status={r.Status} | Error={r.ErrorClass} | Duration={r.DurationMs}ms | Detail={r.ErrorMessage}");
            }
        }
        catch
        {
            // Ignore DB errors when copying logs
        }

        try
        {
            Clipboard.SetText(sb.ToString());
            StatusMessage = "کل لاگ‌ها و جزئیات اجرا با موفقیت در کلیپ‌بورد کپی شد (Ctrl+V برای ارسال).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"خطا در کپی به کلیپ‌بورد: {ex.Message}";
        }
    }

    /// <summary>Clears the in-memory log view.</summary>
    [RelayCommand]
    public void Clear()
    {
        Entries.Clear();
        StatusMessage = "لیست لاگ پاک شد.";
    }
}
