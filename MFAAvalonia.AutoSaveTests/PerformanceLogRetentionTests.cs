using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using Newtonsoft.Json.Linq;

static class PerformanceLogRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Old = Now.UtcDateTime.AddDays(-8);
    private const string Stamp = "20261201-010203-123456";
    private const string Id = "00642212-1623-4492-8911-7d06424c1bc0";
    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        PreferenceRoundtrip();
        await ScopeAndAgeAsync();
        await MixedPackagesAndLocksAsync();
        await UnsafePathsAndLinksAsync();
        await SchedulingAndCancellationAsync();
        await TaskYieldAsync();
        Console.WriteLine("Performance log retention tests passed (7-day UTC boundary, scope, persistence, mixed packages, locks, links, idle scheduling, cancellation)");
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "fixtures", "retention-" + Guid.NewGuid().ToString("N")));
        public string Data => Path.Combine(Root, "data");
        public string Source => Path.Combine(Root, "source");
        public JObject Paths => new()
        {
            ["realtime_recordings"] = Path.Combine(Source, "debug", "recordings"),
            ["result_captures"] = Path.Combine(Source, "screencap"),
            ["maafw_debug"] = Path.Combine(Source, "debug"),
        };

        public string Write(string relative, DateTime? modified = null, bool data = false)
        {
            var path = Path.Combine(data ? Data : Source, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "演出日志");
            File.SetLastWriteTimeUtc(path, modified ?? Old);
            return path;
        }

        public string Package(string kind, params (string Name, DateTime Modified)[] files)
        {
            var relative = Path.Combine("debug", "recordings", kind + "-" + Stamp);
            foreach (var file in files) Write(Path.Combine(relative, file.Name), file.Modified);
            var path = Path.Combine(Source, relative);
            foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories).Reverse())
                Directory.SetLastWriteTimeUtc(directory, Old);
            Directory.SetLastWriteTimeUtc(path, Old);
            return path;
        }

        public PerformanceLogRetention Service(TaskMaintenanceCoordinator? coordinator = null, Func<bool>? enabled = null,
            Func<bool>? queued = null, Func<DateTimeOffset>? now = null, Func<Task<JObject?>>? load = null) =>
            new(Data, load ?? (() => Task.FromResult<JObject?>(Paths)), enabled ?? (() => true),
                coordinator ?? new TaskMaintenanceCoordinator(), queued ?? (() => false), now ?? (() => Now));

        public void Dispose()
        {
            var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "fixtures")) + Path.DirectorySeparatorChar;
            if (!Root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("测试清理越界");
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private static void PreferenceRoundtrip()
    {
        // 全局设置只落在本测试构建输出目录，且逐字节恢复已有测试设置。
        var config = GlobalConfiguration.ConfigPath;
        Assert(Path.GetFullPath(config).StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase),
            "retention preference test escaped isolated build output");
        var original = File.Exists(config) ? File.ReadAllBytes(config) : null;
        try
        {
            var values = File.Exists(config) ? JObject.Parse(File.ReadAllText(config)) : new JObject();
            values.Remove(PerformanceLogRetentionPreference.Key);
            File.WriteAllText(config, values.ToString());
            Assert(PerformanceLogRetentionPreference.Enabled, "missing preference must default to enabled");
            var model = new PerformanceProfileSettingsUserControlModel();
            model.PerformanceLogRetentionEnabled = false;
            Assert(!new PerformanceProfileSettingsUserControlModel().PerformanceLogRetentionEnabled,
                "disabled global preference was not persisted across model recreation");
            Assert(JObject.Parse(File.ReadAllText(config)).Value<string>(PerformanceLogRetentionPreference.Key) == "False",
                "switch did not save a global MFA preference");
            model.PerformanceLogRetentionEnabled = true;
            Assert(new PerformanceProfileSettingsUserControlModel().PerformanceLogRetentionEnabled, "enabled preference was not persisted");
            GlobalConfiguration.SetValue(PerformanceLogRetentionPreference.Key, "unexpected");
            Assert(!PerformanceLogRetentionPreference.Enabled, "invalid preference enabled destructive cleanup");
        }
        finally
        {
            if (original != null) File.WriteAllBytes(config, original);
            else File.Delete(config);
        }
    }

    private static async Task ScopeAndAgeAsync()
    {
        using var f = new Fixture();
        var deleted = new List<string>();
        foreach (var kind in new[] { "realtime", "coop", "versus", "challenge", "single-formal", "single-rehearsal",
                     "calibration", "calibration-rehearsal", "calibration-formal", "continuous", "medley", "listener",
                     "cooperative-startup", "cooperative-reentry", "final-cover-failure" })
            deleted.Add(f.Package(kind, ("nested/trace.jsonl", Old)));
        deleted.Add(f.Write($"debug/recordings/native-start-{Id}/trace.json"));
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(deleted.Last())!, Old);
        deleted.Add(f.Write($"debug/recordings/room-entry-cooperative-{Stamp}-abcdef12/trace.json"));
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(deleted.Last())!, Old);
        foreach (var name in new[] { "realtime-result-20261201-010203-abcdef12.json", "realtime-result-20261201-010203-abcdef12.png",
                     "realtime-result-timeout-20261201-010203-abcdef12.png", "realtime-result-title-20261201-010203-abcdef12.png",
                     "realtime-life-failed-20261201-010203-abcdef12.png", "realtime-startup-timeout-20261201-010203-abcdef12.png",
                     $"preparation-identity-{Id}.png", "medley-0123456789abcdef0123456789abcdef-song1.json",
                     "medley-result-timeout-0123456789abcdef0123456789abcdef.png", $"medley-selection-not-delivered-song2-{Stamp}.png" })
            deleted.Add(f.Write("screencap/" + name));
        deleted.Add(f.Write($"debug/native-jlog/{Id}.jsonl"));
        deleted.Add(f.Write($"debug/native-feedback/{Id}.json"));
        deleted.Add(f.Write("screencap/realtime-result-20261201-010204-abcdef12.json", data: true));
        var protectedFiles = new[]
        {
            f.Write("logs/log-20261201.log"), f.Write("debug/maa.log"), f.Write("debug/other.json"),
            f.Write("config/settings.json"), f.Write("profiles/profile.json"), f.Write("resource/charts/chart.json"),
            f.Write($"debug/recordings/manual-flow-{Stamp}/capture.mp4"), f.Write($"debug/recordings/unknown-{Stamp}/trace.json"),
            f.Write("screencap/other.png"), f.Write($"debug/native-jlog/{Id}.other"),
            f.Write("screencap/realtime-result-20261201-010205-abcdef12.json", Now.UtcDateTime.AddDays(-7)),
            f.Write("screencap/realtime-result-20261201-010206-abcdef12.json", Now.UtcDateTime.AddDays(-7).AddTicks(1)),
        };
        var before = f.Write("screencap/realtime-result-20261201-010207-abcdef12.json", Now.UtcDateTime.AddDays(-7).AddSeconds(-1));
        var service = f.Service();
        await service.CheckAsync();
        Assert(deleted.All(path => !File.Exists(path) && !Directory.Exists(path)) && !File.Exists(before), "expired known performance artifacts survived");
        Assert(protectedFiles.All(File.Exists), "boundary, manual or unrelated artifacts were deleted");
        Assert(service.LastResult is { DeletedFiles: > 0, Failures.Count: 0 }, "cleanup accounting or known package removal failed");
        Assert(PerformanceLogRetention.PlanRoots(f.Source, f.Paths).Count == 4, "identical source/data roots were not deduplicated");
    }

    private static async Task MixedPackagesAndLocksAsync()
    {
        using var f = new Fixture();
        var mixed = f.Package("coop", ("old.json", Old), ("nested/recent.json", Now.UtcDateTime));
        var boundary = f.Package("versus", ("old.json", Old), ("boundary.json", Now.UtcDateTime.AddDays(-7)));
        var locked = f.Package("challenge", ("first.json", Old), ("locked.json", Old));
        var unknown = f.Package("calibration", ("old.json", Old), ("notes.txt", Old));
        var protectedDirectory = f.Package("continuous", ("old.json", Old), ("profiles/keep.json", Old));
        using var held = new FileStream(Path.Combine(locked, "locked.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var service = f.Service();
        await service.CheckAsync();
        Assert(File.Exists(Path.Combine(mixed, "old.json")) && File.Exists(Path.Combine(boundary, "old.json")), "mixed/boundary package was partially deleted");
        Assert(File.Exists(Path.Combine(locked, "first.json")) && service.LastResult?.Failures.Count == 1,
            "locked package lost files or failed without diagnostics");
        Assert(File.Exists(Path.Combine(unknown, "old.json")) && File.Exists(Path.Combine(protectedDirectory, "old.json")),
            "unknown file/protected directory did not preserve the entire package");
        var changing = f.Package("single-rehearsal", ("old.json", Old));
        var oldFile = Path.Combine(changing, "old.json");
        var inserted = false;
        var changed = PerformanceLogRetention.CleanCandidate(changing, true, Now.UtcDateTime.AddDays(-7), () =>
        {
            if (inserted) return;
            try
            {
                // 仅在预检已持有旧文件后注入新文件，不依赖遍历次数或顺序。
                using var probe = new FileStream(oldFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return;
            }
            catch (IOException) { }
            File.WriteAllText(Path.Combine(changing, "recent.json"), "新增演出记录");
            Directory.SetLastWriteTimeUtc(changing, Now.UtcDateTime);
            inserted = true;
        });
        Assert(inserted && changed.DeletedFiles == 0 && changed.Failures.Count == 1
               && File.Exists(oldFile) && File.Exists(Path.Combine(changing, "recent.json")),
            "directory change after preflight partially deleted a recent mixed package");
        var failure = PerformanceLogRetention.CleanCandidate(Path.Combine(f.Root, "missing"), true, Old, () => { });
        Assert(failure.DeletedFiles == 0 && failure.Failures.Count == 1, "missing/invalid package error escaped containment");
    }

    private static async Task UnsafePathsAndLinksAsync()
    {
        using var f = new Fixture();
        var old = f.Write("screencap/realtime-result-20261201-010203-abcdef12.json");
        foreach (var invalid in new[] { "relative/debug", Path.Combine(f.Source, "config", "debug"),
                     Path.Combine(f.Source, "debug", "..", "debug"), Path.Combine(f.Root, "other", "debug") })
        {
            var paths = f.Paths;
            paths["maafw_debug"] = invalid;
            var service = f.Service(load: () => Task.FromResult<JObject?>(paths));
            await service.CheckAsync();
            Assert(File.Exists(old) && service.Status.Contains("暂缓"), "unsafe/incoherent sidecar permitted any deletion");
        }
        await f.Service(load: () => Task.FromResult<JObject?>(null)).CheckAsync();
        Assert(File.Exists(old), "missing sidecar enabled local cleanup");
        var outside = Path.Combine(f.Root, "outside");
        Directory.CreateDirectory(outside);
        var protectedFile = Path.Combine(outside, "keep.json");
        File.WriteAllText(protectedFile, "保留");
        var package = f.Package("single-formal", ("old.json", Old));
        var link = Path.Combine(package, "linked");
        if (OperatingSystem.IsWindows())
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            Assert(process.ExitCode == 0, "isolated junction fixture creation failed: " + await process.StandardError.ReadToEndAsync());
        }
        else Directory.CreateSymbolicLink(link, outside);
        try
        {
            Directory.SetLastWriteTimeUtc(package, Old);
            await f.Service().CheckAsync();
            Assert(File.Exists(protectedFile) && File.Exists(Path.Combine(package, "old.json")), "linked package was followed or partially deleted");
            var paths = f.Paths;
            paths["maafw_debug"] = Path.Combine(link, "debug");
            try { PerformanceLogRetention.PlanRoots(f.Data, paths); throw new Exception("linked ancestor accepted"); }
            catch (IOException) { }
            catch (InvalidDataException) { }
        }
        finally { Directory.Delete(link); }
    }

    private static async Task SchedulingAndCancellationAsync()
    {
        using var f = new Fixture();
        var now = Now;
        var old = f.Write("screencap/realtime-result-20261201-010203-abcdef12.json");
        var gate = new TaskMaintenanceCoordinator();
        var queued = true;
        var enabled = false;
        var service = f.Service(gate, () => enabled, () => queued, () => now);
        await service.CheckAsync();
        Assert(File.Exists(old), "disabled cleanup deleted files");
        enabled = true;
        await service.CheckAsync();
        Assert(File.Exists(old), "queued task did not defer cleanup");
        queued = false;
        using (await gate.BeginTaskAsync(default)) await service.CheckAsync();
        Assert(File.Exists(old), "running task did not defer cleanup");
        using (gate.TryBeginMaintenance(() => false)!) await service.CheckAsync();
        Assert(File.Exists(old), "manual cache/chart maintenance overlapped retention");
        await service.CheckAsync();
        Assert(!File.Exists(old) && !gate.IsBusy, "idle retry failed or leaked lease");
        var next = f.Write("screencap/realtime-result-20261201-010204-abcdef12.json");
        now = now.AddHours(23);
        await service.CheckAsync();
        Assert(File.Exists(next), "daily cleanup ran early");
        now = now.AddHours(1);
        await service.CheckAsync();
        Assert(!File.Exists(next), "resident daily recheck did not run");
        var pendingPaths = new TaskCompletionSource<JObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = f.Service(load: () => { entered.TrySetResult(); return pendingPaths.Task; });
        var running = canceled.CheckAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        canceled.SettingChanged(false);
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(!gate.IsBusy && canceled.LastResult == null, "disable during sidecar read did not stop cleanup");
        pendingPaths.TrySetResult(f.Paths);
        var pendingShutdown = new TaskCompletionSource<JObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = f.Service(load: () => { entered.TrySetResult(); return pendingShutdown.Task; });
        running = shutdown.CheckAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdown.Shutdown();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        pendingShutdown.TrySetResult(f.Paths);
        Assert(shutdown.LastResult == null, "shutdown completed destructive work after cancellation");
        var broken = f.Service(load: () => throw new IOException("synthetic sidecar error"));
        await broken.CheckAsync();
        Assert(broken.Status.Contains("synthetic sidecar error"), "background exception was not contained/diagnosed");
    }

    private static async Task TaskYieldAsync()
    {
        using var f = new Fixture();
        var package = f.Package("medley", ("old.json", Old));
        var gate = new TaskMaintenanceCoordinator();
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = Task.Run(async () =>
        {
            using var lease = gate.TryBeginMaintenance(() => false, cancel.Cancel)!;
            entered.SetResult();
            await proceed.Task;
            try { PerformanceLogRetention.CleanCandidate(package, true, Now.UtcDateTime.AddDays(-7), cancel.Token.ThrowIfCancellationRequested); }
            catch (OperationCanceledException) { }
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var newTask = gate.BeginTaskAsync(default);
        Assert(cancel.IsCancellationRequested && !newTask.IsCompleted, "task did not request maintenance yield before entry");
        proceed.SetResult();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        using (await newTask.WaitAsync(TimeSpan.FromSeconds(5))) { }
        Assert(File.Exists(Path.Combine(package, "old.json")) && !gate.IsBusy, "yield damaged package or leaked maintenance lease");
    }
}
