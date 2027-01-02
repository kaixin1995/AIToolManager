using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common.Config;
using Core.Common.Tools;

namespace AIToolManager.App.ViewModels;

public sealed class AiToolRowVm : ObservableObject
{
    public AiToolStatusSnapshot Snapshot { get; }

    public AiToolRowVm(AiToolStatusSnapshot snapshot) => Snapshot = snapshot;

    public string Id => Snapshot.Id;
    public string DisplayName => Snapshot.Definition.DisplayName;
    public string Description => Snapshot.Definition.Description;
    public string? InstalledPath => Snapshot.InstalledPath;
    public bool HasInstalledPath => !string.IsNullOrWhiteSpace(Snapshot.InstalledPath);
    public string ChangelogUrl => Snapshot.ReleaseUrl ?? Snapshot.Definition.ChangelogUrl;
    public bool HasChangelog => !string.IsNullOrWhiteSpace(ChangelogUrl);
    public string InstallSourceLabel => Snapshot.IsInstalled ? Snapshot.InstallSource : "";

    public string CategoryLabel => Snapshot.Definition.Category switch
    {
        AiToolCategory.CoreClient => "核心客户端",
        AiToolCategory.CompanionDesktop => "常用桌面",
        AiToolCategory.CompanionCli => "常用 CLI",
        _ => "管理器自身",
    };

    public string StatusKind => Snapshot.UpdateAvailable ? "warning"
        : Snapshot.IsInstalled ? "success"
        : "muted";

    public string StatusBadgeText => Snapshot.UpdateAvailable ? "可升级"
        : Snapshot.IsInstalled ? (string.IsNullOrWhiteSpace(Snapshot.LatestVersion) ? "已安装" : "已最新")
        : "未安装";

    public string VersionSummaryText
    {
        get
        {
            if (Snapshot.UpdateAvailable)
                return $"{Snapshot.LocalVersion ?? "?"} → {Snapshot.LatestVersion ?? "?"}";
            if (Snapshot.IsInstalled)
                return !string.IsNullOrWhiteSpace(Snapshot.LocalVersion)
                    ? (!string.IsNullOrWhiteSpace(Snapshot.LatestVersion) ? $"v{Snapshot.LocalVersion}（最新）" : $"v{Snapshot.LocalVersion}")
                    : "已安装";
            return !string.IsNullOrWhiteSpace(Snapshot.LatestVersion)
                ? $"未安装 · 最新 v{Snapshot.LatestVersion}"
                : "未安装";
        }
    }

    public string RowTooltip
    {
        get
        {
            var lines = new List<string> { Snapshot.Definition.Description };
            if (!string.IsNullOrWhiteSpace(Snapshot.InstalledPath))
                lines.Add($"路径：{Snapshot.InstalledPath}");
            if (!string.IsNullOrWhiteSpace(Snapshot.LatestReleaseDate))
                lines.Add($"发布：{Snapshot.LatestReleaseDate}");
            if (!string.IsNullOrWhiteSpace(Snapshot.CheckError))
                lines.Add($"检测提示：{Snapshot.CheckError}");
            return string.Join("\n", lines);
        }
    }

    public bool IsExternalAction => Snapshot.Definition.InstallMethod is AiToolInstallMethod.MsixStoreOrOfficial or AiToolInstallMethod.GitHubSelfRelease;

    public string PrimaryActionLabel => Snapshot.Definition.InstallMethod switch
    {
        AiToolInstallMethod.GitHubSelfRelease => Snapshot.UpdateAvailable ? "下载新版" : "发布页",
        AiToolInstallMethod.MsixStoreOrOfficial => Snapshot.IsInstalled ? "检查升级" : "官方下载",
        AiToolInstallMethod.AntigravityDesktopDownloader or AiToolInstallMethod.DeepSeekHarnessDesktopDownloader
            => Snapshot.UpdateAvailable ? "下载升级" : (Snapshot.IsInstalled ? "重装/检查" : "下载安装"),
        _ => Snapshot.UpdateAvailable ? "升级" : (Snapshot.IsInstalled ? "更新" : "安装"),
    };

    public bool IsPrimaryHighlight => Snapshot.UpdateAvailable || !Snapshot.IsInstalled;
}

public partial class ToolUpdatesViewModel : ObservableObject, IDisposable
{
    private readonly Action<IReadOnlyList<AiToolStatusSnapshot>>? _snapshotsHandler;
    private readonly StringBuilder _logBuilder = new();
    private CancellationTokenSource? _activeCts;
    private int _disposed;
    private int _initialLoadTriggered;
    private bool _suppressAutoSave;

    public ObservableCollection<AiToolRowVm> Tools { get; } = new();

    [ObservableProperty] private bool _autoCheckEnabled = true;
    [ObservableProperty] private int _checkIntervalHours = 12;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckButtonLabel))]
    private bool _isChecking;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpgradeAllButtonLabel))]
    private bool _isInstalling;

    public string CheckButtonLabel => IsChecking ? "检查中…" : "检查更新";
    public string UpgradeAllButtonLabel => IsInstalling ? "升级中…" : "一键升级 CLI";
    [ObservableProperty] private string _activeToolName = "";
    [ObservableProperty] private string _summaryText = "点击「检查更新」检测本地与官方最新版本";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdates))]
    private int _updateCount;

    public bool HasUpdates => UpdateCount > 0;
    [ObservableProperty] private bool _hasUpdatableCliTools;
    [ObservableProperty] private bool _showLogConsole;
    [ObservableProperty] private string _consoleLogText = "";
    [ObservableProperty] private bool _canCancelAction;

    public string IntervalPresetKey => CheckIntervalHours switch
    {
        6 => "6",
        12 => "12",
        24 => "24",
        _ => "custom",
    };

    public event Action<string>? Toast;
    public event Action? ToolsInventoryChanged;

    public ToolUpdatesViewModel()
    {
        ReloadFromConfig();
        if (AppServices.ToolUpdates is { } svc)
        {
            _snapshotsHandler = list =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(() => ApplySnapshots(list));
                else
                    ApplySnapshots(list);
            };
            svc.SnapshotsChanged += _snapshotsHandler;
            ApplySnapshots(svc.GetSnapshots());
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelActiveAction();
        if (_snapshotsHandler is not null && AppServices.ToolUpdates is not null)
            AppServices.ToolUpdates.SnapshotsChanged -= _snapshotsHandler;
    }

    public void ReloadFromConfig()
    {
        _suppressAutoSave = true;
        try
        {
            var cfg = AppServices.Config?.ToolUpdates ?? new ToolUpdatesConfig();
            cfg.EnsureNormalized();
            AutoCheckEnabled = cfg.AutoCheckEnabled;
            CheckIntervalHours = cfg.CheckIntervalHours;
            OnPropertyChanged(nameof(IntervalPresetKey));
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    partial void OnAutoCheckEnabledChanged(bool value) => PersistSettingsIfReady();
    partial void OnCheckIntervalHoursChanged(int value)
    {
        OnPropertyChanged(nameof(IntervalPresetKey));
        PersistSettingsIfReady();
    }

    private void PersistSettingsIfReady()
    {
        if (_suppressAutoSave || AppServices.Config is null) return;
        AppServices.Config.ToolUpdates ??= new ToolUpdatesConfig();
        AppServices.Config.ToolUpdates.AutoCheckEnabled = AutoCheckEnabled;
        AppServices.Config.ToolUpdates.CheckIntervalHours = Math.Clamp(CheckIntervalHours, 1, 168);
        AppServices.SaveConfigInBackground();
    }

    [RelayCommand]
    private void SetCheckInterval(string hoursText)
    {
        if (int.TryParse(hoursText, out int h))
            CheckIntervalHours = Math.Clamp(h, 1, 168);
    }

    public void ApplySnapshots(IReadOnlyList<AiToolStatusSnapshot> snapshots)
    {
        Tools.Clear();
        foreach (var s in snapshots)
            Tools.Add(new AiToolRowVm(s));

        int updates = snapshots.Count(s => s.UpdateAvailable);
        int installed = snapshots.Count(s => s.IsInstalled);
        UpdateCount = updates;
        HasUpdatableCliTools = snapshots.Any(s =>
            s.UpdateAvailable
            && s.Definition.SupportsSilentCliUpgrade);

        var lastChecked = snapshots.Select(s => s.CheckedAtUtc).Where(t => t > DateTimeOffset.MinValue).DefaultIfEmpty().Max();
        string timePart = lastChecked > DateTimeOffset.MinValue
            ? $" · 上次检查 {lastChecked.ToLocalTime():HH:mm}"
            : "";

        SummaryText = updates > 0
            ? $"发现 {updates} 个可升级工具（已安装 {installed}/{snapshots.Count}）{timePart}"
            : (lastChecked > DateTimeOffset.MinValue
                ? $"全部已检测工具均为最新（已安装 {installed}/{snapshots.Count}）{timePart}"
                : $"待检查（支持 {snapshots.Count} 款常用 AI 工具）");
    }

    public async Task EnsureLoadedAsync()
    {
        if (AppServices.ToolUpdates is null || IsChecking) return;
        if (Interlocked.CompareExchange(ref _initialLoadTriggered, 1, 0) != 0) return;

        bool neverProbed = Tools.Count == 0 || Tools.All(t => t.Snapshot.CheckedAtUtc == DateTimeOffset.MinValue);
        if (!neverProbed) return;

        if (AutoCheckEnabled)
        {
            await CheckAllCoreAsync(silentToast: true);
        }
        else
        {
            try
            {
                var list = await AppServices.ToolUpdates.ProbeLocalOnlyAsync(forceRefreshDiscovery: false);
                ApplySnapshots(list);
            }
            catch { }
        }
    }

    [RelayCommand]
    public Task CheckAllAsync() => CheckAllCoreAsync(silentToast: false);

    private async Task CheckAllCoreAsync(bool silentToast)
    {
        if (AppServices.ToolUpdates is null || IsChecking) return;
        IsChecking = true;
        SummaryText = "正在检测本地版本与官方最新发布…";
        try
        {
            var list = await AppServices.ToolUpdates.CheckAllAsync(forceRefreshDiscovery: true);
            ApplySnapshots(list);
            ToolsInventoryChanged?.Invoke();
            if (!silentToast)
            {
                int updates = list.Count(s => s.UpdateAvailable);
                Toast?.Invoke(updates > 0 ? $"检查完成：发现 {updates} 个可升级工具" : "检查完成：所有已检测工具均为最新");
            }
        }
        catch (Exception ex)
        {
            SummaryText = $"检查失败：{ex.Message}";
            if (!silentToast)
                Toast?.Invoke($"检查工具更新失败：{ex.Message}");
        }
        finally
        {
            IsChecking = false;
        }
    }

    [RelayCommand]
    public async Task InstallOrUpgradeToolAsync(AiToolRowVm? row)
    {
        if (row is null || AppServices.ToolUpdates is null || IsInstalling) return;
        await ExecuteSingleToolActionAsync(row);
    }

    [RelayCommand]
    public async Task UpgradeAllCliAsync()
    {
        if (AppServices.ToolUpdates is null || IsInstalling) return;
        var targets = Tools.Where(t =>
            t.Snapshot.UpdateAvailable
            && t.Snapshot.Definition.SupportsSilentCliUpgrade)
            .ToList();
        if (targets.Count == 0)
        {
            Toast?.Invoke("当前没有可自动升级的 CLI 工具");
            return;
        }

        IsInstalling = true;
        ShowLogConsole = true;
        ClearConsole();
        AppendLog($"=== 开始批量升级 {targets.Count} 个 CLI 工具 ===");
        _activeCts = new CancellationTokenSource();
        CanCancelAction = true;

        int ok = 0, fail = 0;
        try
        {
            foreach (var row in targets)
            {
                if (_activeCts.IsCancellationRequested) break;
                ActiveToolName = row.DisplayName;
                AppendLog($"\n--- 正在升级 {row.DisplayName} ---");
                var res = await AppServices.ToolUpdates.InstallOrUpgradeAsync(row.Id, AppendLogFromWorker, _activeCts.Token);
                if (res.Success) ok++;
                else fail++;
            }
            ToolsInventoryChanged?.Invoke();
            Toast?.Invoke(fail == 0 ? $"批量升级完成：共 {ok} 个成功" : $"批量升级完成：成功 {ok}，失败 {fail}");
        }
        finally
        {
            ActiveToolName = "";
            CanCancelAction = false;
            _activeCts.Dispose();
            _activeCts = null;
            IsInstalling = false;
        }
    }

    private async Task ExecuteSingleToolActionAsync(AiToolRowVm row)
    {
        IsInstalling = true;
        ActiveToolName = row.DisplayName;
        if (!row.IsExternalAction)
        {
            ShowLogConsole = true;
            ClearConsole();
            AppendLog($"=== {row.PrimaryActionLabel}：{row.DisplayName} ===");
        }
        _activeCts = new CancellationTokenSource();
        CanCancelAction = true;
        try
        {
            var res = await AppServices.ToolUpdates.InstallOrUpgradeAsync(row.Id, AppendLogFromWorker, _activeCts.Token);
            if (!res.OpenedExternalPage && res.Success)
                ToolsInventoryChanged?.Invoke();
            Toast?.Invoke(res.Summary);
        }
        finally
        {
            ActiveToolName = "";
            CanCancelAction = false;
            _activeCts.Dispose();
            _activeCts = null;
            IsInstalling = false;
        }
    }

    [RelayCommand]
    public void CancelActiveAction()
    {
        try { _activeCts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private void ToggleLogConsole() => ShowLogConsole = !ShowLogConsole;

    [RelayCommand]
    private void OpenChangelog(AiToolRowVm? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.ChangelogUrl)) return;
        try { Process.Start(new ProcessStartInfo { FileName = row.ChangelogUrl, UseShellExecute = true }); }
        catch (Exception ex) { Toast?.Invoke($"打开页面失败：{ex.Message}"); }
    }

    [RelayCommand]
    private void OpenFolder(AiToolRowVm? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.InstalledPath)) return;
        var dir = Directory.Exists(row.InstalledPath) ? row.InstalledPath : Path.GetDirectoryName(row.InstalledPath);
        if (string.IsNullOrWhiteSpace(dir)) return;
        try { Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true }); }
        catch (Exception ex) { Toast?.Invoke($"打开目录失败：{ex.Message}"); }
    }

    private void ClearConsole()
    {
        lock (_logBuilder) _logBuilder.Clear();
        ConsoleLogText = "";
    }

    private void AppendLogFromWorker(string line)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            _ = dispatcher.BeginInvoke(() => AppendLog(line));
        else
            AppendLog(line);
    }

    private void AppendLog(string line)
    {
        lock (_logBuilder)
        {
            _logBuilder.AppendLine(line);
            if (_logBuilder.Length > 24000)
                _logBuilder.Remove(0, _logBuilder.Length - 20000);
            ConsoleLogText = _logBuilder.ToString().TrimEnd();
        }
    }
}
