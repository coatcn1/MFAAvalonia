using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Controls.Notifications;
using MFAAvalonia.Helper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SukiUI.Toasts;
using SukiUI.MessageBox;
using SukiUI.Controls;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.ViewModels.UsersControls.Settings;

public sealed partial class PerformanceProfileSettingsUserControlModel : ViewModelBase
{
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly DebouncedAsyncAction _runtimeAutoSave;
    private readonly DebouncedAsyncAction _profileAutoSave;
    private readonly HashSet<string> _acceptedProfileEditConfirmed = [];
    private JObject? _pendingRuntimeOptions;
    private ProfileSaveRequest? _pendingProfileSave;
    private int _suspendAutoSave;
    private bool _runtimeOptionsLoaded;
    private Task? _initialLoadTask;
    private bool _refreshPending;

    // 只复用进行中的首次加载；读取失败后重新挂载允许重试，成功后不覆盖待保存编辑。
    public Task EnsureLoadedAsync()
    {
        if (_runtimeOptionsLoaded) return Task.CompletedTask;
        if (_initialLoadTask is { IsCompleted: false }) return _initialLoadTask;
        return _initialLoadTask = RefreshAsync();
    }

    public string[] Difficulties { get; } = ["Easy", "Normal", "Hard", "Expert", "Special"];
    public ObservableCollection<PerformanceProfileItem> Profiles { get; } = [];
    public ObservableCollection<ArtifactLocationItem> ArtifactLocations { get; } = [];

    public bool PerformanceLogRetentionEnabled
    {
        get => PerformanceLogRetentionPreference.Enabled;
        set
        {
            if (PerformanceLogRetentionPreference.TrySave(value))
                PerformanceLogRetention.Shared.SettingChanged(value);
            else StatusText = "演出日志自动清理设置保存失败，已保留原设置；配置异常时暂停自动清理。";
            OnPropertyChanged();
        }
    }

    [ObservableProperty] private string _difficulty = "Easy";
    [ObservableProperty] private PerformanceProfileItem? _selectedProfile;
    [ObservableProperty] private string _selectionText = "尚未加载";
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private string _chartCatalogText = "尚未读取本地谱面清单";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private int _targetFps = 60;
    [ObservableProperty] private int _timingOffsetMs;
    [ObservableProperty] private int _frameTimeoutMs = 150;
    [ObservableProperty] private int _playfieldTimeoutMs = 1500;
    [ObservableProperty] private bool _skipProcessConflictCleanup;
    [ObservableProperty] private bool _skipResultCheck;
    [ObservableProperty] private bool _noteSpeedSettingsEnabled = true;
    [ObservableProperty] private bool _chartPredictionEnabled = true;
    [ObservableProperty] private bool _chartPredictPresses = true;
    [ObservableProperty] private bool _nativeRealtimeEnabled;
    [ObservableProperty] private bool _highResolutionEnabled;
    [ObservableProperty] private bool _nativeLifeFeedbackEnabled;
    [ObservableProperty] private int _nativeLifeFeedbackInitialStepMs = 45;
    [ObservableProperty] private bool _nativeWaitJitterFilterEnabled;
    [ObservableProperty] private bool _nativeRandomGreatEnabled;
    [ObservableProperty] private decimal _nativeRandomGreatBasePercent = 2m;
    [ObservableProperty] private int _nativeRandomGreatLevelStart = 26;
    [ObservableProperty] private decimal _nativeRandomGreatPerLevelPercent = 1m;
    [ObservableProperty] private decimal _nativeRandomGreatMaxPercent = 10m;
    [ObservableProperty] private int _nativeRandomGreatOffsetMs = 60;
    [ObservableProperty] private bool _cooperativeJitterEnabled = true;
    [ObservableProperty] private bool _cooperativeMemberLoadingGuardEnabled = true;
    [ObservableProperty] private bool _bestdoriAutoUpdateEnabled = true;
    [ObservableProperty] private int _bestdoriAutoUpdateIntervalHours = 24;
    [ObservableProperty] private string _bestdoriSyncStatus = BestdoriUpdateService.Shared.Status;
    [ObservableProperty] private int _playFailureRetryCount = 1;
    [ObservableProperty] private int _liveBoostTarget = 3;
    [ObservableProperty] private bool _liveBoostSettingsEnabled = true;
    [ObservableProperty] private decimal _easyCalibrationSpeed = 2.00m;
    [ObservableProperty] private decimal _normalCalibrationSpeed = 2.00m;
    [ObservableProperty] private decimal _hardCalibrationSpeed = 2.00m;
    [ObservableProperty] private decimal _expertCalibrationSpeed = 5.00m;
    [ObservableProperty] private decimal _specialCalibrationSpeed = 5.00m;

    public PerformanceProfileSettingsUserControlModel()
    {
        var weakModel = new WeakReference<PerformanceProfileSettingsUserControlModel>(this);
        BestdoriUpdateService.Shared.StatusChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (weakModel.TryGetTarget(out var model)) model.BestdoriSyncStatus = BestdoriUpdateService.Shared.Status;
        });
        var debounce = TimeSpan.FromMilliseconds(500);
        _runtimeAutoSave = new DebouncedAsyncAction(
            SavePendingRuntimeOptionsAsync,
            debounce,
            exception => ReportAutoSaveFailureAsync("演出运行设置", exception));
        _profileAutoSave = new DebouncedAsyncAction(
            SavePendingProfileAsync,
            debounce,
            exception => ReportAutoSaveFailureAsync("Profile 参数", exception));
    }

    partial void OnDifficultyChanged(string value) => _ = RefreshAsync();

    partial void OnSelectedProfileChanged(PerformanceProfileItem? value)
    {
        if (value == null) return;
        _suspendAutoSave++;
        try
        {
            LoadProfileSettings(value);
        }
        finally
        {
            _suspendAutoSave--;
        }
    }

    partial void OnTargetFpsChanged(int value) => ScheduleProfileAutoSave();
    partial void OnTimingOffsetMsChanged(int value) => ScheduleProfileAutoSave();
    partial void OnFrameTimeoutMsChanged(int value) => ScheduleProfileAutoSave();
    partial void OnPlayfieldTimeoutMsChanged(int value) => ScheduleProfileAutoSave();
    partial void OnSkipProcessConflictCleanupChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnSkipResultCheckChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNoteSpeedSettingsEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnChartPredictionEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnChartPredictPressesChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRealtimeEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnHighResolutionEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNativeLifeFeedbackEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNativeLifeFeedbackInitialStepMsChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnNativeWaitJitterFilterEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatBasePercentChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatLevelStartChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatPerLevelPercentChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatMaxPercentChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnNativeRandomGreatOffsetMsChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnCooperativeJitterEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnCooperativeMemberLoadingGuardEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnBestdoriAutoUpdateEnabledChanged(bool value)
    {
        BestdoriUpdateService.Shared.SetAutomaticEnabled(value);
        ScheduleRuntimeAutoSave();
    }
    partial void OnBestdoriAutoUpdateIntervalHoursChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnPlayFailureRetryCountChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnLiveBoostTargetChanged(int value) => ScheduleRuntimeAutoSave();
    partial void OnLiveBoostSettingsEnabledChanged(bool value) => ScheduleRuntimeAutoSave();
    partial void OnEasyCalibrationSpeedChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnNormalCalibrationSpeedChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnHardCalibrationSpeedChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnExpertCalibrationSpeedChanged(decimal value) => ScheduleRuntimeAutoSave();
    partial void OnSpecialCalibrationSpeedChanged(decimal value) => ScheduleRuntimeAutoSave();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy) return;
        // 显式刷新先等待自动保存完成，避免旧磁盘快照覆盖 pending 编辑。
        if (_pendingRuntimeOptions != null || _pendingProfileSave != null)
        {
            _refreshPending = true;
            StatusText = "正在保存当前修改，完成后刷新";
            // 保存耗尽后保留的编辑由用户刷新重新驱动；已有 debounce 或确认中的保存不重复入队。
            if (_pendingRuntimeOptions != null) _runtimeAutoSave.ScheduleIfIdle();
            if (_pendingProfileSave != null) _profileAutoSave.ScheduleIfIdle();
            return;
        }
        _refreshPending = false;
        // 本次读取失败后不允许把未完整加载的界面状态自动写回。
        _runtimeOptionsLoaded = false;
        _suspendAutoSave++;
        try
        {
            await RunAsync(async () =>
            {
                var result = await ProfileManagerClient.InvokeAsync(new JObject
                {
                    ["operation"] = "list", ["difficulty"] = Difficulty
                });
                var selection = (JObject?)result["selection"];
                var selectedName = selection?.Value<string>("profile");
                Profiles.Clear();
                foreach (var token in result["profiles"] as JArray ?? [])
                {
                    var value = (JObject)token;
                    Profiles.Add(new PerformanceProfileItem(
                        value,
                        value.Value<string>("filename") == selectedName));
                }

                var runtime = (JObject?)result["runtime_options"];
                SkipProcessConflictCleanup =
                    runtime?.Value<bool?>("skip_process_conflict_cleanup") ?? false;
                SkipResultCheck =
                    runtime?.Value<bool?>("skip_result_check") ?? false;
                NoteSpeedSettingsEnabled =
                    runtime?.Value<bool?>("note_speed_settings_enabled")
                    ?? runtime?.Value<bool?>("game_effect_settings_enabled")
                    ?? true;
                ChartPredictionEnabled =
                    runtime?.Value<bool?>("chart_prediction_enabled") ?? true;
                ChartPredictPresses =
                    runtime?.Value<bool?>("chart_predict_presses") ?? true;
                NativeRealtimeEnabled =
                    runtime?.Value<bool?>("native_realtime_enabled") ?? false;
                LoadHighResolutionOption(runtime);
                LoadNativeExperimentalOptions(runtime);
                LoadRandomGreatOptions(runtime);
                CooperativeJitterEnabled =
                    runtime?.Value<bool?>("cooperative_jitter_enabled") ?? true;
                LoadCooperativeMemberLoadingGuard(runtime);
                LoadBestdoriAutoUpdateOptions(runtime);
                LoadLiveBoostTarget(runtime);
                PlayFailureRetryCount = Math.Clamp(
                    runtime?.Value<int?>("play_failure_retry_count") ?? 1, 0, 99);
                var speeds = (JObject?)runtime?["calibration_note_speeds"];
                EasyCalibrationSpeed = speeds?.Value<decimal?>("Easy") ?? 2.00m;
                NormalCalibrationSpeed = speeds?.Value<decimal?>("Normal") ?? 2.00m;
                HardCalibrationSpeed = speeds?.Value<decimal?>("Hard") ?? 2.00m;
                ExpertCalibrationSpeed = speeds?.Value<decimal?>("Expert") ?? 5.00m;
                SpecialCalibrationSpeed = speeds?.Value<decimal?>("Special") ?? 5.00m;
                ArtifactLocations.Clear();
                foreach (var item in await ProfileManagerClient.LoadArtifactLocationsAsync())
                    ArtifactLocations.Add(item);
                ChartCatalogText = await ProfileManagerClient.LoadChartCatalogStatusAsync();

                SelectedProfile = Profiles.FirstOrDefault(profile => profile.Filename == selectedName)
                                  ?? Profiles.FirstOrDefault();
                var mode = selection?.Value<string>("mode") == "pinned"
                    ? "手动选择"
                    : "自动匹配";
                var source = selection?.Value<string>("source_difficulty") ?? "无";
                var error = selection?.Value<string>("error");
                SelectionText = string.IsNullOrEmpty(error)
                    ? $"当前使用：{selectedName ?? "无可用 Profile"} · {mode} · 来源难度 {source}"
                    : $"当前选择已阻止正式演奏：{error}";
                StatusText = $"共 {Profiles.Count} 个本机 Profile；双击行可设为当前，参数修改后自动保存";
                _runtimeOptionsLoaded = true;
            });
        }
        finally
        {
            _suspendAutoSave--;
        }
    }

    private void LoadProfileSettings(PerformanceProfileItem value)
    {
        TargetFps = value.Settings.Value<int?>("target_fps") ?? 60;
        TimingOffsetMs = value.Settings.Value<int?>("timing_offset_ms") ?? 0;
        FrameTimeoutMs = value.Settings.Value<int?>("frame_timeout_ms") ?? 150;
        PlayfieldTimeoutMs = value.Settings.Value<int?>("playfield_timeout_ms") ?? 1500;
    }

    private JObject CaptureRuntimeOptions() => new()
    {
        ["skip_process_conflict_cleanup"] = SkipProcessConflictCleanup,
        ["skip_result_check"] = SkipResultCheck,
        ["note_speed_settings_enabled"] = NoteSpeedSettingsEnabled,
        ["chart_prediction_enabled"] = ChartPredictionEnabled,
        ["chart_predict_presses"] = ChartPredictPresses,
        ["native_realtime_enabled"] = NativeRealtimeEnabled,
        ["high_resolution_enabled"] = HighResolutionEnabled,
        ["native_life_feedback_enabled"] = NativeLifeFeedbackEnabled,
        ["native_life_feedback_initial_step_ms"] = ValidateNativeLifeFeedbackInitialStep(NativeLifeFeedbackInitialStepMs),
        ["native_wait_jitter_filter_enabled"] = NativeWaitJitterFilterEnabled,
        ["native_random_great_enabled"] = NativeRandomGreatEnabled,
        ["native_random_great_base_percent"] = ValidateRandomGreatNumber(NativeRandomGreatBasePercent, 0, 20, "native_random_great_base_percent"),
        ["native_random_great_level_start"] = (int)ValidateRandomGreatNumber(NativeRandomGreatLevelStart, 1, 40, "native_random_great_level_start"),
        ["native_random_great_per_level_percent"] = ValidateRandomGreatNumber(NativeRandomGreatPerLevelPercent, 0, 20, "native_random_great_per_level_percent"),
        ["native_random_great_max_percent"] = ValidateRandomGreatNumber(NativeRandomGreatMaxPercent, 0, 20, "native_random_great_max_percent"),
        ["native_random_great_offset_ms"] = (int)ValidateRandomGreatNumber(NativeRandomGreatOffsetMs, 35, 60, "native_random_great_offset_ms"),
        ["cooperative_jitter_enabled"] = CooperativeJitterEnabled,
        ["cooperative_member_loading_guard_enabled"] = CooperativeMemberLoadingGuardEnabled,
        ["bestdori_auto_update_enabled"] = BestdoriAutoUpdateEnabled,
        ["bestdori_auto_update_interval_hours"] = BestdoriAutoUpdateIntervalHours,
        ["play_failure_retry_count"] = PlayFailureRetryCount,
        ["live_boost_target"] = ValidateLiveBoostTarget(LiveBoostTarget),
        ["live_boost_settings_enabled"] = LiveBoostSettingsEnabled,
        ["calibration_note_speeds"] = new JObject
        {
            ["Easy"] = EasyCalibrationSpeed,
            ["Normal"] = NormalCalibrationSpeed,
            ["Hard"] = HardCalibrationSpeed,
            ["Expert"] = ExpertCalibrationSpeed,
            ["Special"] = SpecialCalibrationSpeed
        }
    };

    private void LoadHighResolutionOption(JObject? runtime)
    {
        var token = runtime?["high_resolution_enabled"];
        if (token != null && token.Type != JTokenType.Boolean)
            throw new InvalidDataException("high_resolution_enabled 必须是布尔值");
        // 旧配置保持关闭；读取失败仍由既有加载门禁阻止自动保存默认值。
        HighResolutionEnabled = token?.Value<bool>() ?? false;
    }

    private static int ValidateLiveBoostTarget(int value)
    {
        if (value is < 0 or > 3)
            throw new InvalidDataException("live_boost_target 必须是 0..3 的整数");
        return value;
    }

    private void LoadLiveBoostTarget(JObject? runtime)
    {
        var enabledToken = runtime?["live_boost_settings_enabled"];
        if (enabledToken != null && enabledToken.Type != JTokenType.Boolean)
            throw new InvalidDataException("live_boost_settings_enabled 必须是布尔值");
        var token = runtime?["live_boost_target"];
        if (token != null && token.Type != JTokenType.Integer)
            throw new InvalidDataException("live_boost_target 必须是 0..3 的整数");
        var target = ValidateLiveBoostTarget(token?.Value<int>() ?? 3);
        // 整组校验通过后再赋值，非法目标或开关不能留下部分加载状态。
        var enabled = enabledToken?.Value<bool>() ?? true;
        LiveBoostSettingsEnabled = enabled;
        LiveBoostTarget = target;
    }

    private static int ValidateNativeLifeFeedbackInitialStep(int value)
    {
        if (value is < 30 or > 45)
            throw new InvalidDataException("native_life_feedback_initial_step_ms 必须是 30..45 的整数");
        return value;
    }

    private void LoadNativeExperimentalOptions(JObject? runtime)
    {
        static bool Read(JObject? source, string key)
        {
            var value = source?[key];
            if (value != null && value.Type != JTokenType.Boolean)
                throw new InvalidDataException($"{key} 必须是布尔值");
            return value?.Value<bool>() ?? false;
        }
        // 先校验整个实验选项组，失败时不能留下半组新值供自动保存。
        var life = Read(runtime, "native_life_feedback_enabled");
        var wait = Read(runtime, "native_wait_jitter_filter_enabled");
        var stepToken = runtime?["native_life_feedback_initial_step_ms"];
        if (stepToken != null && stepToken.Type != JTokenType.Integer)
            throw new InvalidDataException("native_life_feedback_initial_step_ms 必须是 30..45 的整数");
        int step;
        try { step = ValidateNativeLifeFeedbackInitialStep(stepToken?.Value<int>() ?? 45); }
        catch (OverflowException ex)
        { throw new InvalidDataException("native_life_feedback_initial_step_ms 必须是 30..45 的整数", ex); }
        NativeLifeFeedbackEnabled = life;
        NativeLifeFeedbackInitialStepMs = step;
        NativeWaitJitterFilterEnabled = wait;
    }

    private static decimal ValidateRandomGreatNumber(decimal value, decimal low, decimal high, string key)
    {
        if (value < low || value > high) throw new InvalidDataException($"{key} 必须在 {low}..{high} 之间");
        return value;
    }

    private void LoadRandomGreatOptions(JObject? runtime)
    {
        static decimal Read(JObject? source, string key, decimal fallback, decimal low, decimal high, bool integer = false)
        {
            var token = source?[key];
            if (token == null) return fallback;
            if (token.Type != JTokenType.Integer && (integer || token.Type != JTokenType.Float))
                throw new InvalidDataException($"{key} 类型无效");
            try { return ValidateRandomGreatNumber(token.Value<decimal>(), low, high, key); }
            catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
            { throw new InvalidDataException($"{key} 必须是有限数字", ex); }
        }
        var token = runtime?["native_random_great_enabled"];
        if (token != null && token.Type != JTokenType.Boolean)
            throw new InvalidDataException("native_random_great_enabled 必须是布尔值");
        var enabled = token?.Value<bool>() ?? false;
        var basis = Read(runtime, "native_random_great_base_percent", 2m, 0, 20);
        var start = (int)Read(runtime, "native_random_great_level_start", 26, 1, 40, true);
        var increment = Read(runtime, "native_random_great_per_level_percent", 1m, 0, 20);
        var maximum = Read(runtime, "native_random_great_max_percent", 10m, 0, 20);
        var offset = (int)Read(runtime, "native_random_great_offset_ms", 60, 35, 60, true);
        // 全组校验成功才替换；读取失败保留已有选择，禁止默认值覆盖用户配置。
        NativeRandomGreatEnabled = enabled;
        NativeRandomGreatBasePercent = basis;
        NativeRandomGreatLevelStart = start;
        NativeRandomGreatPerLevelPercent = increment;
        NativeRandomGreatMaxPercent = maximum;
        NativeRandomGreatOffsetMs = offset;
    }

    private void LoadCooperativeMemberLoadingGuard(JObject? runtime)
    {
        var value = runtime?["cooperative_member_loading_guard_enabled"];
        if (value != null && value.Type != JTokenType.Boolean)
            throw new InvalidDataException("cooperative_member_loading_guard_enabled 必须是布尔值");
        // 旧配置没有字段时开启保护，显式 false 必须按用户选择保留。
        CooperativeMemberLoadingGuardEnabled = value?.Value<bool>() ?? true;
    }

    private void LoadBestdoriAutoUpdateOptions(JObject? runtime)
    {
        var plan = ProfileManagerClient.ParseAutoUpdateOptions(runtime, null);
        BestdoriAutoUpdateEnabled = plan.Enabled;
        BestdoriAutoUpdateIntervalHours = plan.IntervalHours;
        // 成功重载时即使属性值未变化，也要更新服务的即时允许状态。
        BestdoriUpdateService.Shared.SetAutomaticEnabled(plan.Enabled);
    }

    private JObject CaptureProfileSettings() => new()
    {
        ["target_fps"] = TargetFps,
        ["timing_offset_ms"] = TimingOffsetMs,
        ["frame_timeout_ms"] = FrameTimeoutMs,
        ["playfield_timeout_ms"] = PlayfieldTimeoutMs
    };

    private void ScheduleRuntimeAutoSave()
    {
        // 演出运行设置未成功加载前禁止自动保存：否则一次失败的读取会把
        // 界面上的默认值整体写回，覆盖用户已有设置。
        if (_suspendAutoSave > 0 || !_runtimeOptionsLoaded) return;
        _pendingRuntimeOptions = CaptureRuntimeOptions();
        StatusText = "演出运行设置已修改，正在自动保存…";
        _runtimeAutoSave.Schedule();
    }

    private void ScheduleProfileAutoSave()
    {
        if (_suspendAutoSave > 0 || SelectedProfile == null) return;
        _pendingProfileSave = new ProfileSaveRequest(
            SelectedProfile.Filename,
            SelectedProfile.Accepted,
            CaptureProfileSettings());
        StatusText = "Profile 参数已修改，正在自动保存…";
        _profileAutoSave.Schedule();
    }

    private async Task SavePendingRuntimeOptionsAsync()
    {
        var options = (JObject?)_pendingRuntimeOptions?.DeepClone();
        if (options == null) return;
        await _saveGate.WaitAsync();
        try
        {
            await ProfileManagerClient.InvokeAsync(new JObject
            {
                ["operation"] = "update-runtime-options",
                ["runtime_options"] = options
            });
        }
        finally
        {
            _saveGate.Release();
        }
        if (JToken.DeepEquals(_pendingRuntimeOptions, options)) _pendingRuntimeOptions = null;
        StatusText = "演出运行设置已自动保存";
        await RefreshAfterPendingSaveAsync();
    }

    private async Task SavePendingProfileAsync()
    {
        var request = _pendingProfileSave;
        if (request == null) return;
        if (
            request.Accepted
            && !_acceptedProfileEditConfirmed.Contains(request.Filename)
        )
        {
            var answer = await SukiMessageBox.ShowDialog(new SukiMessageBoxHost
            {
                Content = "修改后此 Profile 将撤销验收，正式演奏与挑战演出会被阻止，直到重新校准。是否继续自动保存？",
                ActionButtonsPreset = SukiMessageBoxButtons.YesNo,
                IconPreset = SukiMessageBoxIcons.Warning
            }, new SukiMessageBoxOptions { Title = "确认修改已验收 Profile" });
            if (answer is not SukiMessageBoxResult.Yes)
            {
                _profileAutoSave.Cancel();
                _pendingProfileSave = null;
                if (SelectedProfile?.Filename == request.Filename)
                {
                    _suspendAutoSave++;
                    try
                    {
                        LoadProfileSettings(SelectedProfile);
                    }
                    finally
                    {
                        _suspendAutoSave--;
                    }
                }
                StatusText = "已取消修改，并恢复已验收 Profile 的原值";
                await RefreshAfterPendingSaveAsync();
                return;
            }
            _acceptedProfileEditConfirmed.Add(request.Filename);
        }

        await _saveGate.WaitAsync();
        try
        {
            await ProfileManagerClient.InvokeAsync(new JObject
            {
                ["operation"] = "update-settings",
                ["profile"] = request.Filename,
                ["settings"] = request.Settings
            });
        }
        finally
        {
            _saveGate.Release();
        }
        if (ReferenceEquals(_pendingProfileSave, request)) _pendingProfileSave = null;
        StatusText = request.Accepted
            ? "Profile 参数已自动保存；验收已撤销，需重新校准"
            : "Profile 参数已自动保存";
        if (request.Accepted) _refreshPending = true;
        await RefreshAfterPendingSaveAsync();
    }

    private Task RefreshAfterPendingSaveAsync()
    {
        // 同时等待两类 pending，尤其不能越过已验收 Profile 的确认门禁。
        return _refreshPending && _pendingRuntimeOptions == null && _pendingProfileSave == null
            ? RefreshAsync() : Task.CompletedTask;
    }

    private Task ReportAutoSaveFailureAsync(string scope, Exception exception)
    {
        using var logScope = LoggerHelper.PushContext(source: "PerformanceSettings", operation: "AutoSave");
        LoggerHelper.Error($"{scope}自动保存失败（已重试一次）", exception);
        StatusText = $"{scope}自动保存失败（已重试一次）：{exception.Message}";
        Instances.ToastManager.CreateToast()
            .WithTitle("演出设置")
            .WithContent(StatusText)
            .OfType(NotificationType.Error)
            .Dismiss()
            .After(TimeSpan.FromSeconds(8))
            .Queue();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task SyncBestdoriChartsAsync()
    {
        var succeeded = await RunAsync(async () =>
        {
            StatusText = "正在同步 Bestdori 谱面；已有文件会校验后复用…";
            await BestdoriUpdateService.Shared.RunManualAsync(message =>
            {
                if (!string.IsNullOrWhiteSpace(message))
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = $"谱面同步：{message}");
            });
            ChartCatalogText = await ProfileManagerClient.LoadChartCatalogStatusAsync();
            StatusText = $"Bestdori 谱面同步完成；{ChartCatalogText}";
        });
        if (!succeeded)
            ChartCatalogText = await ProfileManagerClient.LoadChartCatalogStatusAsync();
    }

    [RelayCommand]
    private async Task CopyPathAsync(ArtifactLocationItem? item)
    {
        if (item == null) return;
        await RunAsync(async () =>
        {
            var clipboard = Instances.Clipboard ?? throw new InvalidOperationException("剪贴板当前不可用");
            await clipboard.SetTextAsync(item.Path);
            StatusText = $"已复制路径：{item.Path}";
        });
    }

    [RelayCommand]
    private async Task OpenDirectoryAsync(ArtifactLocationItem? item)
    {
        if (item == null) return;
        await RunAsync(() =>
        {
            if (!Directory.Exists(item.Path))
                throw new DirectoryNotFoundException($"目录不存在：{item.Path}");
            Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
            StatusText = $"已打开目录：{item.Path}";
            return Task.CompletedTask;
        });
    }

    public async Task SetCurrentProfileAsync(PerformanceProfileItem? profile)
    {
        if (profile == null) return;
        SelectedProfile = profile;
        var succeeded = await RunAsync(async () =>
        {
            // 当前选择属于任务难度槽位；高难度 Profile 可作为兼容来源，
            // 但不能把 Easy/Hard 的选择误写进 Expert/Special 槽位。
            await ProfileManagerClient.InvokeAsync(
                CreateSetCurrentProfileRequest(Difficulty, profile.Filename));
        });
        if (succeeded) await RefreshAsync();
    }

    internal static JObject CreateSetCurrentProfileRequest(
        string difficulty,
        string filename) => new()
    {
        ["operation"] = "pin",
        ["difficulty"] = difficulty,
        ["profile"] = filename
    };

    private async Task<bool> RunAsync(Func<Task> action,
        [System.Runtime.CompilerServices.CallerMemberName] string operation = "")
    {
        if (IsBusy) return false;
        IsBusy = true;
        try { await action(); return true; }
        catch (Exception ex)
        {
            using var logScope = LoggerHelper.PushContext(source: "PerformanceSettings", operation: operation);
            LoggerHelper.Error("演出设置操作失败", ex);
            StatusText = $"Profile 管理器调用失败：{ex.Message}";
            Instances.ToastManager.CreateToast().WithTitle("演出设置").WithContent(StatusText).OfType(NotificationType.Error).Dismiss().After(TimeSpan.FromSeconds(8)).Queue();
            return false;
        }
        finally { IsBusy = false; }
    }
}

internal sealed record ProfileSaveRequest(
    string Filename,
    bool Accepted,
    JObject Settings);

public sealed class DebouncedAsyncAction : IDisposable
{
    private readonly object _sync = new();
    private readonly Func<Task> _action;
    private readonly Func<Exception, Task> _onFailure;
    private readonly TimeSpan _delay;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private CancellationTokenSource? _pending;
    private bool _disposed;

    public DebouncedAsyncAction(
        Func<Task> action,
        TimeSpan delay,
        Func<Exception, Task>? onFailure = null)
    {
        _action = action;
        _delay = delay;
        _onFailure = onFailure ?? (_ => Task.CompletedTask);
    }

    public void Schedule()
        => Schedule(replacePending: true);

    public void ScheduleIfIdle()
        => Schedule(replacePending: false);

    private void Schedule(bool replacePending)
    {
        CancellationTokenSource pending;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!replacePending && _pending != null) return;
            _pending?.Cancel();
            _pending?.Dispose();
            pending = new CancellationTokenSource();
            _pending = pending;
        }
        _ = RunAsync(pending);
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _pending?.Cancel();
            _pending?.Dispose();
            _pending = null;
        }
    }

    private async Task RunAsync(CancellationTokenSource pending)
    {
        try
        {
            await Task.Delay(_delay, pending.Token);
            await _serial.WaitAsync(pending.Token);
            try
            {
                if (pending.IsCancellationRequested) return;
                Exception? failure = null;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        await _action();
                        return;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        if (attempt == 0)
                            await Task.Delay(TimeSpan.FromMilliseconds(150));
                    }
                }
                await _onFailure(failure!);
            }
            finally
            {
                _serial.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_pending, pending))
                    _pending = null;
            }
            pending.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _pending?.Cancel();
            _pending?.Dispose();
            _pending = null;
        }
        _serial.Dispose();
    }
}

public sealed class ArtifactLocationItem
{
    public ArtifactLocationItem(string key, string path)
    {
        Key = key;
        Path = path;
        Exists = Directory.Exists(path);
        LastUpdated = Exists ? Directory.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss") : "—";
    }

    public string Key { get; }
    public string Path { get; }
    public bool Exists { get; }
    public string ExistsText => Exists ? "存在" : "不存在";
    public string LastUpdated { get; }
    public string Label => Key switch
    {
        "profiles" => "Profile 目录",
        "realtime_recordings" => "实时录像与轨迹",
        "result_captures" => "结算截图与 JSON",
        "maafw_debug" => "MaaFW 日志与错误截图",
        "mfa_logs" => "MFA 界面日志",
        _ => Key
    };
}

public sealed class PerformanceProfileItem
{
    private readonly JObject _value;
    public PerformanceProfileItem(JObject value, bool isCurrentSelection = false)
    {
        _value = value;
        IsCurrentSelection = isCurrentSelection;
    }
    public bool IsCurrentSelection { get; }
    public string Filename => _value.Value<string>("filename") ?? string.Empty;
    public string Difficulty => _value.Value<string>("difficulty") ?? "?";
    public bool Accepted => _value.Value<bool?>("accepted") == true;
    public string AcceptedText => Accepted ? "已验收" : "未验收";
    public string EnvironmentMatchText => _value.Value<bool?>("environment_match") switch { true => "匹配", false => "不匹配", _ => "运行时核验" };
    public string CreatedAt => _value.Value<string>("created_at") ?? "—";
    public string AcceptedAt => _value.Value<string>("accepted_at") ?? "—";
    public string ModifiedAt => _value.Value<string>("modified_at") ?? "—";
    public string NoteSpeedText =>
        ((JObject?)_value["environment"])?.Value<decimal?>("note_speed")?.ToString("F2")
        ?? "—";
    public string EngineText
    {
        get
        {
            var engine = ((JObject?)_value["environment"])?["engine"]?.ToString();
            return string.Equals(engine, "native", StringComparison.OrdinalIgnoreCase)
                ? "Native"
                : "Legacy";
        }
    }
    public JObject Settings => (JObject?)_value["settings"] ?? new JObject();
    public string EnvironmentText
    {
        get
        {
            var env = (JObject?)_value["environment"];
            if (env == null) return "旧版环境记录不可用";
            var resolution = env["resolution"] is JArray r ? string.Join("×", r.Values<int>()) : "?";
            return $"{resolution} · DPI {env["dpi"]} · {env["game_fps"]} FPS · 画质 {env["render_quality"]} · 音符速度 {env["note_speed"]}";
        }
    }
    public string CalibrationRecordsText
    {
        get
        {
            var rehearsals = _value["rehearsals"] as JArray;
            var formal = _value["formal_validation"] ?? _value["formal"];
            if (rehearsals == null || formal == null) return "旧版记录不可用";
            var lines = rehearsals.Select((item, index) => $"排练 {index + 1}：{FormatRecord(item)}").ToList();
            lines.Add($"正式验证：{FormatRecord(formal)}");
            return string.Join(Environment.NewLine, lines);
        }
    }
    private static string FormatRecord(JToken token)
    {
        // Calibration sessions keep recognition fields under ``result`` so
        // the attempt can also carry stage, artifact paths and stop reasons.
        // Older profiles stored the fields directly on the attempt.  Read
        // both layouts instead of rendering every judgement count as "—".
        var result = token["result"] ?? token;
        string V(string key) => result[key]?.ToString() ?? "—";
        var suggestion = token["suggested_timing_offset_ms"]?.ToString()
                         ?? token["timing_suggestion_ms"]?.ToString()
                         ?? result["suggested_timing_offset_ms"]?.ToString()
                         ?? result["timing_suggestion_ms"]?.ToString() ?? "—";
        return $"歌曲 {V("song_id")} · P/G/Gd/B/M {V("perfect")}/{V("great")}/{V("good")}/{V("bad")}/{V("miss")} · Fast/Slow {V("fast")}/{V("slow")} · 命中率 {V("hit_rate")} · 置信度 {V("confidence")} · 时序建议 {suggestion} ms · 通过 {V("passed")}";
    }
}

internal static class ProfileManagerClient
{
    // 管道协议与 Windows 控制台代码页无关；无 BOM 避免污染 Python 输入，严格解码保留真实坏字节错误。
    private static readonly Encoding PipeEncoding = new UTF8Encoding(false, true);
    public static async Task<JObject?> LoadCacheArtifactPathsAsync()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "profile-manager.json"))) return null;
        return (JObject?)(await LoadConfigAsync().ConfigureAwait(false))["artifact_paths"];
    }

    internal static BestdoriUpdatePlan ParseAutoUpdateOptions(JObject? runtime, DateTimeOffset? lastSuccess)
    {
        var enabled = runtime?["bestdori_auto_update_enabled"];
        var interval = runtime?["bestdori_auto_update_interval_hours"];
        if (enabled != null && enabled.Type != JTokenType.Boolean)
            throw new InvalidDataException("bestdori_auto_update_enabled 必须是布尔值");
        if (interval != null && (interval.Type != JTokenType.Integer || interval.Value<long>() is < 1 or > 720))
            throw new InvalidDataException("bestdori_auto_update_interval_hours 必须为 1..720 的整数");
        return new BestdoriUpdatePlan(enabled?.Value<bool>() ?? true, interval?.Value<int>() ?? 24, lastSuccess);
    }

    public static async Task<BestdoriUpdatePlan> LoadAutoUpdatePlanAsync(CancellationToken token)
    {
        var result = await InvokeAsync(new JObject { ["operation"] = "runtime-options" }, token).ConfigureAwait(false);
        var config = await LoadConfigAsync().ConfigureAwait(false);
        var manifestPath = config["chart_sync"]?.Value<string>("manifest_path")
                           ?? throw new InvalidDataException("chart_sync 缺少 manifest_path");
        DateTimeOffset? last = null;
        if (File.Exists(manifestPath))
        {
            var manifest = JObject.Parse(await File.ReadAllTextAsync(manifestPath, token).ConfigureAwait(false));
            var stamp = manifest.ContainsKey("last_successful_check_at")
                ? manifest.Value<string>("last_successful_check_at") : manifest.Value<string>("generated_at");
            if (DateTimeOffset.TryParse(stamp, out var parsed)) last = parsed;
        }
        return ParseAutoUpdateOptions((JObject?)result["runtime_options"], last);
    }
    private static async Task<JObject> LoadConfigAsync()
    {
        var configPath = Path.Combine(AppContext.BaseDirectory, "profile-manager.json");
        if (!File.Exists(configPath)) throw new FileNotFoundException("未找到部署生成的 profile-manager.json", configPath);
        return JObject.Parse(await File.ReadAllTextAsync(configPath).ConfigureAwait(false));
    }

    public static async Task<ArtifactLocationItem[]> LoadArtifactLocationsAsync()
    {
        var config = await LoadConfigAsync().ConfigureAwait(false);
        var paths = (JObject?)config["artifact_paths"]
                    ?? throw new InvalidDataException("profile-manager.json 缺少 artifact_paths，请重新运行部署脚本");
        return paths.Properties()
            .Select(property => new ArtifactLocationItem(property.Name, property.Value.ToString()))
            .ToArray();
    }

    public static async Task<string> LoadChartCatalogStatusAsync()
    {
        try
        {
            var config = await LoadConfigAsync().ConfigureAwait(false);
            var sync = (JObject?)config["chart_sync"]
                       ?? throw new InvalidDataException("profile-manager.json 缺少 chart_sync，请重新运行部署脚本");
            var manifestPath = sync.Value<string>("manifest_path")
                               ?? throw new InvalidDataException("chart_sync 缺少 manifest_path");
            if (!File.Exists(manifestPath))
                return "本地谱面清单不存在，请先同步";
            var manifest = JObject.Parse(await File.ReadAllTextAsync(manifestPath));
            return FormatChartCatalogStatus(manifest);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            return $"本地谱面状态不可用：{ex.Message}";
        }
    }

    internal static string FormatChartCatalogStatus(JObject manifest)
    {
        var summary = (JObject?)manifest["summary"]
                      ?? throw new InvalidDataException("谱面清单缺少 summary");
        var songs = summary.Value<int?>("songs_with_charts") ?? 0;
        var charts = summary.Value<int?>("charts") ?? 0;
        var jackets = summary.Value<int?>("jackets") ?? 0;
        var errors = (summary.Value<int?>("recoverable_errors") ?? 0)
                     + (summary.Value<int?>("fatal_errors") ?? 0);
        var generatedAt = manifest.Value<string>("generated_at") ?? "未知时间";
        return $"{songs} 首 / {charts} 张谱面 / {jackets} 个封面 / {errors} 个错误 · 更新于 {generatedAt}";
    }

    public static async Task SyncBestdoriChartsAsync(Action<string> progress, CancellationToken token)
    {
        var config = await LoadConfigAsync().ConfigureAwait(false);
        var sync = (JObject?)config["chart_sync"]
                   ?? throw new InvalidDataException("profile-manager.json 缺少 chart_sync，请重新运行部署脚本");
        var startInfo = new ProcessStartInfo(sync.Value<string>("child_exec")
                                             ?? throw new InvalidDataException("chart_sync 缺少 child_exec"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 谱面进度属于人类日志，坏字节不应中止排空或引入 RPC 的严格解析语义。
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            CreateNoWindow = true,
            WorkingDirectory = sync.Value<string>("working_directory") ?? AppContext.BaseDirectory
        };
        foreach (var arg in sync["child_args"]?.Values<string>() ?? [])
            startInfo.ArgumentList.Add(arg);
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, BestdoriUpdateService.Shared.ShutdownToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(45));
        using var child = new CancelableChildProcess(startInfo, timeout.Token);
        var process = child.Process;
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                progress(line);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            // 同步 kill 可能让读取先返回 EOF，已退出的 WaitForExitAsync 不一定抛取消。
            timeout.Token.ThrowIfCancellationRequested();
            BestdoriUpdateService.Shared.ShutdownToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (token.IsCancellationRequested || BestdoriUpdateService.Shared.ShutdownToken.IsCancellationRequested) throw;
            throw new TimeoutException("Bestdori 谱面同步超过 45 分钟，已终止同步器");
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(stderr)
                    ? $"谱面同步器退出码 {process.ExitCode}"
                    : stderr);
    }

    public static async Task<JObject> InvokeAsync(JObject request, CancellationToken token = default)
    {
        var config = await LoadConfigAsync().ConfigureAwait(false);
        var startInfo = new ProcessStartInfo(config.Value<string>("child_exec") ?? throw new InvalidDataException("缺少 child_exec"))
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            StandardInputEncoding = PipeEncoding,
            StandardOutputEncoding = PipeEncoding,
            StandardErrorEncoding = PipeEncoding
        };
        foreach (var arg in config["child_args"]?.Values<string>() ?? []) startInfo.ArgumentList.Add(arg);
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        var environment = (JObject?)config["environment"];
        if (request.Value<string>("operation") == "list" && environment != null)
        {
            var effectiveEnvironment = (JObject)environment.DeepClone();
            var difficulty = request.Value<string>("difficulty");
            if (difficulty is "Expert" or "Special")
                effectiveEnvironment["note_speed"] = 5.0;
            request["environment"] = effectiveEnvironment;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, BestdoriUpdateService.Shared.ShutdownToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var child = new CancelableChildProcess(startInfo, timeout.Token);
        var process = child.Process;
        await process.StandardInput.WriteAsync(request.ToString(Formatting.None)).ConfigureAwait(false);
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            // 解码失败会停止排空管道；必须同时观察读取和退出，及时终止仍在写入的子进程。
            var pending = new List<Task> { process.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                await completed.ConfigureAwait(false);
                pending.Remove(completed);
            }
            timeout.Token.ThrowIfCancellationRequested();
            BestdoriUpdateService.Shared.ShutdownToken.ThrowIfCancellationRequested();
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            // 清理后观察两条读取任务，保留最初的解码、停止或超时原因。
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); }
            catch { }
            throw;
        }
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var response = JObject.Parse(stdout);
        if (process.ExitCode != 0 || response.Value<bool>("ok") != true)
            throw new InvalidOperationException(response.Value<string>("error") ?? stderr.Trim());
        return (JObject?)response["result"] ?? throw new InvalidDataException("Profile 管理器响应缺少 result");
    }
}
