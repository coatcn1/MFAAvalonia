using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MFAAvalonia.Helper;

namespace MFAAvalonia.ViewModels.UsersControls.Settings;

public sealed class ScoreForecastHistoryEntry
{
    internal ScoreForecastResult Result { get; }
    public string Label { get; }
    internal ScoreForecastHistoryEntry(ScoreForecastResult result, int tier)
    {
        Result = result;
        var row = result.Rows.FirstOrDefault(item => item.Tier == tier);
        Label = $"{ScoreForecastResult.BeijingTime(result.IssuedAt)} · 第 {result.EventId} 期 · {row?.Rank} {row?.PredictedText} EP";
    }
}

public partial class ScoreForecastSettingsUserControlModel : ViewModelBase
{
    private readonly Func<string, string, CancellationToken, Task<ScoreForecastResult>> _fetch;
    private readonly Func<string, string, CancellationToken, Task<ScoreForecastResult[]>> _loadHistory;
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _historyRequest;
    private long _selectionGeneration;
    private long _refreshGeneration;
    private long _historyGeneration;
    private bool _updatingRecords;
    private bool _committingFallback;
    private bool _hasRequested;
    private ScoreForecastResult? _displayed;
    public string[] Models { get; } = ["Mashiro", "Rui", "Nanami", "R261", "R301"];
    public string[] Sources { get; } = ["Bestdori", "HHWX"];
    public bool IsResearchModel => SelectedModelIndex is 3 or 4;
    public string ResearchModelHint => $"{(SelectedModelIndex == 4 ? "R301" : "R261")} 研究模型可随时刷新，无需按时打卡。原时段外会标明估计方式。";
    public string[] ChartTiers { get; } = ["T500", "T1000", "T1500", "T2000"];
    private string ModelId => SelectedModelIndex switch { 1 => "rui", 2 => "nanami", 3 => "r261", 4 => "r301", _ => "mashiro" };
    private string SourceId => SelectedSourceIndex == 1 ? "hhwx" : "bestdori";
    private int Tier => new[] { 500, 1000, 1500, 2000 }[Math.Clamp(SelectedTierIndex, 0, 3)];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsResearchModel)), NotifyPropertyChangedFor(nameof(ResearchModelHint))]
    private int _selectedModelIndex;
    [ObservableProperty] private int _selectedSourceIndex;
    [ObservableProperty] private bool _allowSourceFallback = true;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RefreshCommand))] private bool _isBusy;
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private string _statusText = "读取本地记录；点击刷新才联网查询。";
    [ObservableProperty] private string _eventText = "";
    [ObservableProperty] private string _timingText = "";
    [ObservableProperty] private string _remainingText = "";
    [ObservableProperty] private string _provenanceText = "";
    [ObservableProperty] private string _featuredText = "";
    [ObservableProperty] private string _warningText = "";
    [ObservableProperty] private ScoreForecastRow[] _rows = [];
    [ObservableProperty] private int _selectedTierIndex = 2;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChart))] private ScoreForecastRow? _chartRow;
    [ObservableProperty] private long _chartStartAt;
    [ObservableProperty] private long _chartEndAt;
    [ObservableProperty] private string _chartNotice = "";
    [ObservableProperty] private string _reasonText = "";
    [ObservableProperty] private string _currentPointText = "";
    [ObservableProperty] private string _terminalPointText = "";
    [ObservableProperty] private ScoreForecastHistoryEntry[] _historyRecords = [];
    [ObservableProperty] private int _selectedRecordIndex = -1;
    [ObservableProperty] private bool _isHistoricalRecord;
    [ObservableProperty] private string _recordText = "";
    public bool HasChart => ChartRow?.History.Length > 0;

    public ScoreForecastSettingsUserControlModel() : this(ScoreForecastClient.FetchAsync, ScoreForecastClient.LoadHistoryAsync) { }
    internal ScoreForecastSettingsUserControlModel(Func<string, string, CancellationToken, Task<ScoreForecastResult>> fetch,
        Func<string, string, CancellationToken, Task<ScoreForecastResult[]>>? loadHistory = null)
    {
        _fetch = fetch;
        _loadHistory = loadHistory ?? ((_, _, _) => Task.FromResult(Array.Empty<ScoreForecastResult>()));
    }

    partial void OnSelectedModelIndexChanged(int value) => InvalidateSelection();
    partial void OnSelectedSourceIndexChanged(int value)
    {
        if (!_committingFallback) InvalidateSelection();
    }
    partial void OnSelectedTierIndexChanged(int value)
    {
        RebuildRecords(HistoryRecords.Select(item => item.Result).ToArray(), _displayed);
        UpdateChart();
    }
    partial void OnSelectedRecordIndexChanged(int value)
    {
        if (_updatingRecords || value < 0 || value >= HistoryRecords.Length) return;
        Display(HistoryRecords[value].Result, true);
        if (!IsBusy) StatusText = "正在回看本地记录；点击刷新才联网。";
    }

    private static bool SameRecord(ScoreForecastResult? left, ScoreForecastResult? right) => left != null && right != null
        && left.IssuedAt == right.IssuedAt && left.EventId == right.EventId && left.Model == right.Model
        && left.Source.Equals(right.Source, StringComparison.OrdinalIgnoreCase);

    private void RebuildRecords(ScoreForecastResult[] results, ScoreForecastResult? selected)
    {
        _updatingRecords = true;
        try
        {
            HistoryRecords = results.Where(result => Matches(result, ModelId, SourceId))
                .OrderByDescending(result => result.IssuedAt).ThenByDescending(result => result.EventId)
                .DistinctBy(result => (result.IssuedAt, result.EventId)).Take(50)
                .Select(result => new ScoreForecastHistoryEntry(result, Tier)).ToArray();
            SelectedRecordIndex = Array.FindIndex(HistoryRecords, item => SameRecord(item.Result, selected));
        }
        finally { _updatingRecords = false; }
    }

    public async Task LoadHistoryAsync()
    {
        var selection = _selectionGeneration;
        var generation = ++_historyGeneration;
        var model = ModelId;
        var source = SourceId;
        if (_historyRequest != null) _ = _historyRequest.CancelAsync();
        using var request = new CancellationTokenSource();
        _historyRequest = request;
        try
        {
            var records = await _loadHistory(model, source, request.Token);
            if (selection != _selectionGeneration || generation != _historyGeneration || request.IsCancellationRequested) return;
            // 迟到的本地扫描只能补列表，不能把刚联网取得的结果改成历史或换回旧期。
            var selected = _displayed;
            RebuildRecords(HistoryRecords.Select(item => item.Result).Concat(records).ToArray(), selected);
            if (selected == null && HistoryRecords.Length > 0)
            {
                _updatingRecords = true;
                try { SelectedRecordIndex = 0; }
                finally { _updatingRecords = false; }
                Display(HistoryRecords[0].Result, true);
                if (!IsBusy && !_hasRequested) StatusText = "已载入本地历史，尚未联网。";
            }
            else if (!HasResult && !IsBusy && !_hasRequested) StatusText = "暂无本地记录，点击刷新查询。";
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (selection == _selectionGeneration && generation == _historyGeneration && !IsBusy && !_hasRequested)
                StatusText = "本地记录读取失败，可继续刷新查询。";
        }
        finally
        {
            if (ReferenceEquals(_historyRequest, request)) _historyRequest = null;
        }
    }

    private static bool Matches(ScoreForecastResult result, string model, string source) => result.Model == model
        && result.Source.Equals(source, StringComparison.OrdinalIgnoreCase);

    private void Display(ScoreForecastResult result, bool historical, string? recordOrigin = null)
    {
        _displayed = result;
        IsHistoricalRecord = historical;
        RecordText = $"{(historical ? recordOrigin ?? "本地历史 · 未重新联网核验" : "本次联网查询")} · 起报 {ScoreForecastResult.BeijingTime(result.IssuedAt)}（北京）";
        EventText = $"国服 · 第 {result.EventId} 期 · {result.EventName} · {EventTypeName(result.EventType)}";
        TimingText = $"截止：{ScoreForecastResult.BeijingTime(result.EndAt)}\n起报：{ScoreForecastResult.BeijingTime(result.IssuedAt)}（北京时间 UTC+8）";
        ProvenanceText = $"来源：{result.Source} · 模型：{CultureInfo.InvariantCulture.TextInfo.ToTitleCase(result.Model)}";
        ChartStartAt = result.StartAt;
        ChartEndAt = result.EndAt;
        ChartNotice = result.ChartNotice;
        ReasonText = (result.EstimateMode == "early_extension" && !result.Reason.Contains("早期扩展") ? "早期扩展估计 · " : "") + result.Reason;
        Rows = result.Rows;
        UpdateChart();
        WarningText = string.Join("\n", result.Warnings);
        HasResult = true;
        UpdateRemaining();
    }

    private void UpdateChart()
    {
        ChartRow = Rows.FirstOrDefault(row => row.Tier == Tier);
        if (ChartRow is not { } row) { CurrentPointText = TerminalPointText = FeaturedText = ""; return; }
        CurrentPointText = $"{row.Rank} {(IsHistoricalRecord ? "当时报点" : "当前")} {row.CurrentText} EP\n{row.LastReportText}（北京）";
        TerminalPointText = $"{(IsHistoricalRecord ? "当时预测终线" : "预计终线")} {row.PredictedText} EP（增长 {row.GrowthText}）\n{ScoreForecastResult.BeijingTime(ChartEndAt)}（北京）";
        FeaturedText = $"{row.Rank} {(IsHistoricalRecord ? "当时预测" : "预计终线")} {row.PredictedText} EP · 报点 {row.CurrentText} EP";
    }

    private void InvalidateSelection()
    {
        // 先使旧代失效，即使旧请求忽略取消也不能覆盖新选择。
        _selectionGeneration++;
        _refreshGeneration++;
        _hasRequested = false;
        if (_request != null) _ = _request.CancelAsync();
        ClearResult();
        RebuildRecords([], null);
        StatusText = "正在读取所选模型与来源的本地记录…";
        _ = LoadHistoryAsync();
    }

    private bool CanRefresh() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        var generation = ++_refreshGeneration;
        var selection = _selectionGeneration;
        var model = ModelId;
        var source = SourceId;
        var originalSource = Sources[SelectedSourceIndex == 1 ? 1 : 0];
        var attemptedSource = "";
        var switchedReason = "";
        using var request = new CancellationTokenSource();
        _request = request;
        _hasRequested = true;
        IsBusy = true;
        if (_displayed != null && !IsHistoricalRecord) Display(_displayed, true, "上次联网结果");
        StatusText = "正在查询公开榜线并计算预测…";
        try
        {
            ScoreForecastResult result;
            try { result = await _fetch(model, source, request.Token); }
            catch (ScoreForecastSourceUnavailableException ex) when (AllowSourceFallback && generation == _refreshGeneration
                && selection == _selectionGeneration && !request.IsCancellationRequested)
            {
                // 仅后端明确允许时换站一次；成功之前不改用户选择及原有历史。
                switchedReason = ex.Message.Replace("，请切换来源", "").Replace("请切换来源", "").Trim(' ', '。', '，', '；');
                source = source == "bestdori" ? "hhwx" : "bestdori";
                attemptedSource = source == "bestdori" ? "Bestdori" : "HHWX";
                StatusText = $"原站 {originalSource} 榜线停更：{switchedReason}；正在尝试 {attemptedSource}…";
                result = await _fetch(model, source, request.Token);
            }
            if (generation != _refreshGeneration || selection != _selectionGeneration || request.IsCancellationRequested) return;
            if (switchedReason != "" && !AllowSourceFallback) throw new InvalidOperationException("已关闭自动换站，保留原来源记录");
            if (!Matches(result, model, source)) throw new InvalidDataException("返回模型或来源与本次选择不符");
            if (source != SourceId)
            {
                _selectionGeneration++;
                if (_historyRequest != null) _ = _historyRequest.CancelAsync();
                _committingFallback = true;
                try { SelectedSourceIndex = source == "hhwx" ? 1 : 0; }
                finally { _committingFallback = false; }
                RebuildRecords([], null);
            }
            RebuildRecords(new[] { result }.Concat(HistoryRecords.Select(item => item.Result)).ToArray(), result);
            Display(result, false);
            StatusText = switchedReason == "" ? "预测已更新。"
                : $"原站 {originalSource} 榜线停更：{switchedReason}；已改用 {result.Source}，预测已更新。";
            _ = LoadHistoryAsync();
        }
        catch (OperationCanceledException)
        {
            if (generation == _refreshGeneration && selection == _selectionGeneration)
                StatusText = (attemptedSource == "" ? "" : $"已尝试 {attemptedSource}；") + "查询已取消，保留已有记录。";
        }
        catch (Exception ex)
        {
            if (generation == _refreshGeneration && selection == _selectionGeneration)
                StatusText = (attemptedSource == "" ? "" : $"原站 {originalSource} 榜线停更：{switchedReason}；已尝试 {attemptedSource}，自动换站未完成。") + (ex switch
                {
                    TimeoutException => "查询超过 60 秒，已终止计算，可稍后重试。",
                    FileNotFoundException => "未找到预测组件或部署配置，请重新部署。",
                    System.ComponentModel.Win32Exception => "无法启动 Python 预测组件，请检查部署环境。",
                    System.Text.DecoderFallbackException => "预测组件返回了无效的 UTF-8 数据，请重新部署。",
                    InvalidOperationException or InvalidDataException => $"查询未完成：{ex.Message}",
                    _ => "查询未完成，请检查网络和部署环境后重试。"
                });
        }
        finally
        {
            if (ReferenceEquals(_request, request)) { _request = null; IsBusy = false; }
        }
    }

    [RelayCommand]
    public void Cancel()
    {
        if (_historyRequest != null) _ = _historyRequest.CancelAsync();
        if (_request == null) return;
        _refreshGeneration++;
        // 取消回调会终止进程树，异步触发以免清理阻塞界面。
        _ = _request.CancelAsync();
        StatusText = "查询已取消，保留已有记录。";
    }

    public void UpdateRemaining()
    {
        if (!HasResult || _displayed == null) return;
        var issuedRemaining = TimeSpan.FromMilliseconds(_displayed.EndAt - _displayed.IssuedAt).TotalHours;
        var remaining = TimeSpan.FromMilliseconds(Math.Max(0, _displayed.EndAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        RemainingText = $"起报时距截止 {issuedRemaining:F1} 小时 · " + (remaining > TimeSpan.Zero
            ? $"活动尚未结束（现距截止 {(int)remaining.TotalDays} 天 {remaining.Hours} 小时 {remaining.Minutes} 分钟）"
            : "活动已结束，此处为当时的预测。");
    }

    private void ClearResult()
    {
        _displayed = null;
        HasResult = false;
        IsHistoricalRecord = false;
        Rows = [];
        UpdateChart();
        ChartNotice = ReasonText = WarningText = RecordText = "";
        EventText = TimingText = RemainingText = ProvenanceText = "";
    }

    private static string EventTypeName(string type) => type switch
    {
        "story" => "普通活动", "challenge" => "挑战演出", "versus" => "竞演演出",
        "live_try" => "演出试炼", "mission_live" => "任务演出", "medley" => "组曲演出",
        "team_live_festival" => "团队演出节", _ => type
    };
}
