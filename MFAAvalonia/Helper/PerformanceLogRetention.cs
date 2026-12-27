using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using Newtonsoft.Json.Linq;

namespace MFAAvalonia.Helper;

public static class PerformanceLogRetentionPreference
{
    internal const string Key = "PerformanceLogRetentionEnabled";

    public static bool Enabled
    {
        get
        {
            try
            {
                var value = GlobalConfiguration.GetValue(Key, "True");
                // 配置读取失败时不把默认开启当作用户授权。
                return !GlobalConfiguration.HasFileAccessError && bool.TryParse(value, out var enabled) && enabled;
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"读取演出日志保留设置失败：{ex.Message}");
                return false;
            }
        }
    }

    public static bool TrySave(bool enabled)
    {
        try
        {
            if (GlobalConfiguration.HasFileAccessError) return false;
            GlobalConfiguration.SetValue(Key, enabled.ToString());
            return !GlobalConfiguration.HasFileAccessError
                   && bool.TryParse(GlobalConfiguration.GetValue(Key), out var saved) && saved == enabled;
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"保存演出日志保留设置失败：{ex.Message}");
            return false;
        }
    }
}

public sealed class PerformanceLogRetention
{
    public static PerformanceLogRetention Shared { get; } = new(AppPaths.DataRoot,
        ProfileManagerClient.LoadCacheArtifactPathsAsync, () => PerformanceLogRetentionPreference.Enabled,
        TaskMaintenanceCoordinator.Shared,
        () => TaskMaintenanceCoordinator.CheckQueuedTasks(() => MaaProcessor.Processors.Any(p => p.TaskQueue.Count > 0)));

    private const string Timestamp = @"\d{8}-\d{6}-\d{6}";
    private const string Uuid = @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
    private static readonly Regex RecordingName = new(
        @"\A(?:(?:realtime|coop|versus|challenge|single-formal|single-rehearsal|calibration|calibration-rehearsal|calibration-formal|continuous|medley|listener|cooperative-startup|cooperative-reentry|final-cover-failure)-" + Timestamp
        + @"|room-entry-(?:cooperative|versus)-" + Timestamp + @"-[0-9a-f]{8}|native-start-" + Uuid + @")\z", RegexOptions.CultureInvariant);
    private static readonly Regex ResultName = new(
        @"\A(?:(?:realtime-result-(?:(?:timeout|title)-)?|realtime-life-failed-|realtime-startup-timeout-)\d{8}-\d{6}-[0-9a-f]{8}\.(?:png|json)"
        + @"|preparation-identity-" + Uuid + @"\.png|medley-[0-9a-f]{32}-song[123]\.json"
        + @"|medley-result-timeout-[0-9a-f]{32}\.png|medley-selection-not-delivered-song[123]-" + Timestamp + @"\.png)\z", RegexOptions.CultureInvariant);
    private static readonly Regex NativeLogName = new(@"\A" + Uuid + @"\.jsonl\z", RegexOptions.CultureInvariant);
    private static readonly Regex NativeFeedbackName = new(@"\A" + Uuid + @"\.json\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> PackageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".json", ".jsonl", ".png", ".mkv" };
    private static readonly HashSet<string> ProtectedDirectories = new(StringComparer.OrdinalIgnoreCase) { "config", "profiles", "charts" };

    private readonly string _dataRoot;
    private readonly Func<Task<JObject?>> _loadPaths;
    private readonly Func<bool> _enabled;
    private readonly TaskMaintenanceCoordinator _coordinator;
    private readonly Func<bool> _hasQueuedTasks;
    private readonly Func<DateTimeOffset> _now;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _checks = new(1, 1);
    private readonly object _gate = new();
    private CancellationTokenSource? _pass;
    private Task? _loop;
    private DateTimeOffset? _nextCheck;
    public string Status { get; private set; } = "演出日志自动清理尚未检查";
    public CacheCleanupResult? LastResult { get; private set; }

    public PerformanceLogRetention(string dataRoot, Func<Task<JObject?>> loadPaths, Func<bool> enabled,
        TaskMaintenanceCoordinator coordinator, Func<bool> hasQueuedTasks, Func<DateTimeOffset>? now = null)
    {
        _dataRoot = dataRoot;
        _loadPaths = loadPaths;
        _enabled = enabled;
        _coordinator = coordinator;
        _hasQueuedTasks = hasQueuedTasks;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public void Start()
    {
        lock (_gate) _loop ??= Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        try
        {
            // 桌面初始化、实例加载优先；未打开设置页也会进入后台检查。
            await Task.Delay(TimeSpan.FromSeconds(30), _shutdown.Token).ConfigureAwait(false);
            while (true)
            {
                await CheckAsync(_shutdown.Token).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMinutes(1), _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }

    private void CancelPass()
    {
        lock (_gate) _pass?.Cancel();
    }

    public void SettingChanged(bool enabled)
    {
        if (!enabled) CancelPass();
        lock (_gate) _nextCheck = null;
    }

    public void Shutdown()
    {
        _shutdown.Cancel();
        CancelPass();
    }

    public async Task CheckAsync(CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _shutdown.Token);
        if (linked.IsCancellationRequested || !await _checks.WaitAsync(0, linked.Token).ConfigureAwait(false)) return;
        var pass = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        try
        {
            lock (_gate) _pass = pass;
            await Task.Run(() => CleanPassAsync(pass.Token), pass.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { Status = "演出日志清理已让行或取消，下次空闲时重试"; }
        catch (Exception ex)
        {
            lock (_gate) _nextCheck = _now().AddMinutes(15);
            Status = $"演出日志自动清理暂缓：{ex.Message}";
            LoggerHelper.Warning(Status);
        }
        finally
        {
            lock (_gate)
            {
                _pass = null;
                pass.Dispose();
            }
            _checks.Release();
        }
    }

    private void CheckIdle(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_hasQueuedTasks()) throw new OperationCanceledException("任务优先，暂停演出日志清理");
    }

    private async Task CleanPassAsync(CancellationToken token)
    {
        LastResult = null;
        if (!_enabled()) { Status = "演出日志自动清理已关闭或配置不可用"; return; }
        lock (_gate) if (_nextCheck is { } next && _now() < next) return;
        CheckIdle(token);
        if (_coordinator.IsBusy) { Status = "演出日志清理等待任务或维护结束"; return; }
        var paths = await _loadPaths().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // 缺少侧车时不对普通 MFA 生效；所有目标先验证，任何异常均不开始删除。
        if (paths == null) { Status = "演出日志清理未启用：缺少部署路径"; return; }
        var roots = PlanRoots(_dataRoot, paths);
        var cutoff = _now().UtcDateTime.AddDays(-7);
        var failures = new List<CacheCleanupFailure>();
        var deletedFiles = 0;
        long deletedBytes = 0;
        foreach (var (root, kind) in roots)
        {
            CheckIdle(token);
            if (!Directory.Exists(root)) continue;
            CacheMaintenance.RejectLinkedAncestors(root);
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                CheckIdle(token);
                var name = Path.GetFileName(entry);
                var isPackage = kind == "recordings" && RecordingName.IsMatch(name);
                if (!isPackage && !(kind == "results" && ResultName.IsMatch(name))
                    && !(kind == "jlog" && NativeLogName.IsMatch(name))
                    && !(kind == "feedback" && NativeFeedbackName.IsMatch(name))) continue;
                // 每包独立租约；新任务到达时取消当前扫描，释放后立即恢复任务。
                using var lease = _coordinator.TryBeginMaintenance(_hasQueuedTasks, CancelPass);
                if (lease == null) { Status = "演出日志清理等待任务或维护结束"; return; }
                var result = CleanCandidate(entry, isPackage, cutoff, () => CheckIdle(token));
                deletedFiles += result.DeletedFiles;
                deletedBytes += result.DeletedBytes;
                failures.AddRange(result.Failures.Take(Math.Max(0, 20 - failures.Count)));
            }
        }
        LastResult = new CacheCleanupResult(deletedFiles, deletedBytes, failures);
        lock (_gate) _nextCheck = _now().Add(failures.Count > 0 ? TimeSpan.FromMinutes(15) : TimeSpan.FromDays(1));
        Status = $"演出日志自动清理：{LastResult.Describe()}";
        if (deletedFiles > 0 || failures.Count > 0) LoggerHelper.Info(Status);
    }

    internal static IReadOnlyList<(string Path, string Kind)> PlanRoots(string dataRoot, JObject paths)
    {
        string Artifact(string key, params string[] suffix) => paths[key]?.Type == JTokenType.String
            ? CacheMaintenance.ValidateTarget(paths.Value<string>(key)!, suffix)
            : throw new InvalidDataException($"缺少有效演出日志路径：{key}");
        var recordings = Artifact("realtime_recordings", "debug", "recordings");
        var results = Artifact("result_captures", "screencap");
        var diagnostics = Artifact("maafw_debug", "debug");
        var source = Directory.GetParent(diagnostics)!.FullName;
        if (!Directory.GetParent(recordings)!.FullName.Equals(diagnostics, StringComparison.OrdinalIgnoreCase)
            || !Directory.GetParent(results)!.FullName.Equals(source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("演出日志侧车路径必须来自同一项目根目录");
        var roots = new List<(string, string)>();
        foreach (var root in new[] { dataRoot, source })
        {
            string Read(params string[] suffix)
            {
                var path = Path.Combine(new[] { root }.Concat(suffix).ToArray());
                return CacheMaintenance.ValidateTarget(path, suffix);
            }
            roots.Add((Read("debug", "recordings"), "recordings"));
            roots.Add((Read("screencap"), "results"));
            var debug = Read("debug");
            roots.Add((Path.Combine(debug, "native-jlog"), "jlog"));
            roots.Add((Path.Combine(debug, "native-feedback"), "feedback"));
        }
        foreach (var (path, _) in roots) CacheMaintenance.RejectLinkedAncestors(path);
        return roots.DistinctBy(item => item.Item1, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static CacheCleanupResult CleanCandidate(string path, bool package, DateTime cutoff, Action check)
    {
        var failures = new List<CacheCleanupFailure>();
        var held = new List<FileStream>();
        var files = new List<(string Path, long Size, DateTime Modified)>();
        var directories = new List<(string Path, DateTime Modified)>();
        var deleted = 0;
        long bytes = 0;
        try
        {
            var pending = new Stack<string>();
            pending.Push(path);
            while (pending.TryPop(out var current))
            {
                check();
                CacheMaintenance.RejectLinkedAncestors(current);
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("演出包包含链接，整包保留");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!package) return new CacheCleanupResult(0, 0, failures);
                    if (ProtectedDirectories.Contains(Path.GetFileName(current))) return new CacheCleanupResult(0, 0, failures);
                    var modified = Directory.GetLastWriteTimeUtc(current);
                    if (modified >= cutoff) return new CacheCleanupResult(0, 0, failures);
                    directories.Add((current, modified));
                    foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                    {
                        check();
                        pending.Push(entry);
                    }
                }
                else
                {
                    if (current == path && package) return new CacheCleanupResult(0, 0, failures);
                    // 已知演出包中混入手工文件或未确认格式时，也保留整包。
                    if (package && !PackageExtensions.Contains(Path.GetExtension(current))) return new CacheCleanupResult(0, 0, failures);
                    var info = new FileInfo(current);
                    if (info.LastWriteTimeUtc >= cutoff) return new CacheCleanupResult(0, 0, failures);
                    // 预检整包并保持只读共享，锁定或仍有写入者时保留全部内容。
                    held.Add(new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                    files.Add((current, info.Length, info.LastWriteTimeUtc));
                }
            }
            // 目录新增、移除或重命名也会形成近期混合包，删除任何文件前先复核整包结构。
            foreach (var directory in directories)
            {
                check();
                CacheMaintenance.RejectLinkedAncestors(directory.Path);
                if (Directory.GetLastWriteTimeUtc(directory.Path) != directory.Modified)
                    throw new IOException("演出包目录在检查后发生变化，整包保留");
            }
            foreach (var file in files)
            {
                check();
                CacheMaintenance.RejectLinkedAncestors(file.Path);
                var info = new FileInfo(file.Path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LastWriteTimeUtc != file.Modified)
                    throw new IOException("演出包在检查后发生变化，停止清理");
            }
            foreach (var file in files)
            {
                check();
                CacheMaintenance.RejectLinkedAncestors(file.Path);
                File.Delete(file.Path);
                deleted++;
                bytes += file.Size;
            }
            // Windows 的共享删除可能延迟到句柄关闭；先完成文件删除，再删空目录。
            foreach (var handle in held) handle.Dispose();
            held.Clear();
            foreach (var directory in directories.AsEnumerable().Reverse())
            {
                check();
                CacheMaintenance.RejectLinkedAncestors(directory.Path);
                Directory.Delete(directory.Path, false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failures.Add(new CacheCleanupFailure(path, ex.Message));
        }
        finally { foreach (var handle in held) handle.Dispose(); }
        return new CacheCleanupResult(deleted, bytes, failures);
    }
}
