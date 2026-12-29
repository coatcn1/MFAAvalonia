using Avalonia;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using MFAAvalonia.Helper;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Text;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void AdbEndpointGuardDefaultsToEnabledAndHonoursExplicitDisable()
{
    var name = AdbEndpointIdentityGuard.EnableEnvironmentVariable;
    var original = Environment.GetEnvironmentVariable(name);
    try
    {
        foreach (var (value, expected) in new (string?, bool)[] { (null, true), ("1", true), ("0", false) })
        {
            Environment.SetEnvironmentVariable(name, value);
            Assert(AdbEndpointIdentityGuard.IsEnabled == expected,
                $"ADB endpoint guard default/override mismatch: {value ?? "missing"}");
        }
    }
    finally
    {
        Environment.SetEnvironmentVariable(name, original);
    }
}

static void AdbEndpointGuardKeepsLdInputOnSelectedProcess()
{
    const string config = "{\"extras\":{\"ld\":{\"enable\":true,\"pid\":41}}}";
    Assert(AdbEndpointIdentityGuard.TryGetLdTarget("emulator-9998", config, out var port, out var pid)
        && port == 9999 && pid == 41, "LD endpoint was not parsed");
    Assert(!AdbEndpointIdentityGuard.TryGetLdTarget("127.0.0.1:23456", config, out _, out _),
        "non-emulator serial must not be treated as LD");
    Assert(AdbEndpointIdentityGuard.TryGetLdTarget("emulator-9998",
        "{\"extras\":{\"ld\":{\"enable\":true}}}", out _, out var missingPid)
        && missingPid == 0, "LD target with missing process identity must fail closed");
    Assert(!AdbEndpointIdentityGuard.TryGetLdTarget("emulator-9998",
        "{\"extras\":{\"ld\":{\"enable\":false,\"pid\":41}}}", out _, out _),
        "disabled LD extras must keep the original controller scope");

    var ldListener = new AdbTcpListener(IPAddress.Any, 9999, 41);
    var otherListener = new AdbTcpListener(IPAddress.Loopback, 9999, 42);
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid, [ldListener]) == "emulator-9998",
        "LD wildcard listener should retain the emulator serial without collision");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid, [ldListener, otherListener]) == "127.0.0.2:9999",
        "MuMu loopback listener should route LD through the verified alias");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid, [otherListener]) == null,
        "wrong process alone must block LD ADB input");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid, []) == null,
        "missing LD listener must block connection");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid,
        [ldListener, otherListener, new AdbTcpListener(IPAddress.Parse("127.0.0.2"), 9999, 43)]) == null,
        "wrong process on the alias must block connection");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, missingPid, [ldListener]) == null,
        "unknown selected process must not reuse a known listener");
    Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid,
        [new AdbTcpListener(IPAddress.Any, 9999, 43), otherListener]) == null,
        "changed wildcard owner must invalidate the previously resolved route");
}

static void AdbEndpointGuardReadsWindowsPortOwner()
{
    if (!OperatingSystem.IsWindows()) return;

    for (var attempt = 0; attempt < 20; attempt++)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (port % 2 == 0) continue;

            var config = System.Text.Json.JsonSerializer.Serialize(
                new { extras = new { ld = new { enable = true, pid = Environment.ProcessId } } });
            Assert(AdbEndpointIdentityGuard.EnsureSelectedTarget($"emulator-{port - 1}", config, true)
                == $"emulator-{port - 1}", "correct live port owner should retain the serial");
            try
            {
                AdbEndpointIdentityGuard.EnsureSelectedTarget($"emulator-{port - 1}",
                    "{\"extras\":{\"ld\":{\"enable\":true,\"pid\":1}}}", true);
                throw new InvalidOperationException("wrong live port owner was accepted");
            }
            catch (AdbTargetMismatchException)
            {
            }
            Assert(AdbEndpointIdentityGuard.EnsureSelectedTarget($"emulator-{port - 1}",
                "{\"extras\":{\"ld\":{\"enable\":true,\"pid\":1}}}", false)
                == $"emulator-{port - 1}", "disabled guard should keep existing behavior");
            return;
        }
        finally
        {
            listener.Stop();
        }
    }
    throw new InvalidOperationException("could not allocate an odd local TCP port for ADB guard test");
}

static void AdbEndpointGuardRejectsDeclaredLdWithInvalidProcessIdentity()
{
    foreach (var value in new[] { "null", "\"41\"", "{}", "[]", "true", "0", "-1", "2147483648" })
    {
        var config = "{\"extras\":{\"ld\":{\"enable\":true,\"pid\":" + value + "}}}";
        Assert(AdbEndpointIdentityGuard.TryGetLdTarget("emulator-9998", config, out var port, out var pid),
            $"declared LD with invalid pid must remain guarded: {value}");
        Assert(AdbEndpointIdentityGuard.ResolveLdSerial(port, pid,
            [new AdbTcpListener(IPAddress.Any, port, pid)]) == null,
            $"invalid pid must never prove a route, including an unknown listener owner: {value}");
    }
}

static void AdbEndpointGuardKeepsSnapshotAndRetryBoundToTheMainRoute()
{
    if (!OperatingSystem.IsWindows()) return;
    const string config = "{\"extras\":{\"ld\":{\"enable\":true,\"pid\":41}}}";
    const string original = "emulator-9998";
    const string alias = "127.0.0.2:9999";
    AdbEndpointIdentityGuard.EnsureSnapshotRoute(original, config, true, alias, alias);
    foreach (var main in new string?[] { original, null })
    {
        try
        {
            AdbEndpointIdentityGuard.EnsureSnapshotRoute(original, config, true, main, alias);
            throw new InvalidOperationException("snapshot masked a missing or different main route");
        }
        catch (AdbTargetMismatchException) { }
    }
    Assert(!AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, alias, alias),
        "original precheck followed by failed main alias must not restart shared ADB");
    Assert(!AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, original, alias),
        "changed route after failed main must not restart shared ADB");
    Assert(!AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, null, original),
        "unknown actual main route must not restart shared ADB");
    Assert(AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, original, original),
        "unchanged original route should retain legacy retry policy");
    Assert(AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, false, alias, alias),
        "explicitly disabled guard should retain legacy retry policy");
    AdbEndpointIdentityGuard.EnsureSnapshotRoute("custom:9999", config, true, original, alias);

    // 纯控制流 oracle，不创建 Controller，也不执行启动、连接或重启 ADB。
    foreach (var changesBeforeAction in new[] { false, true })
    {
        var attempts = 0;
        var restarts = 0;
        var main = original;
        var resolved = original;
        try
        {
            for (var round = 0; round < 3; round++)
            {
                if (round == 1 && changesBeforeAction) resolved = alias;
                if (!AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, main, resolved))
                    throw new AdbTargetMismatchException("retry route changed before action");
                attempts++;
                if (round == 2) restarts++;
                if (round == 1) main = resolved = alias;
                if (!AdbEndpointIdentityGuard.CanRetrySharedAdb(original, config, true, main, resolved))
                    throw new AdbTargetMismatchException("retry main alias failed");
            }
            throw new InvalidOperationException("unsafe retry chain did not stop");
        }
        catch (AdbTargetMismatchException) { }
        Assert(attempts == (changesBeforeAction ? 1 : 2) && restarts == 0,
            "route changed before or after retry must stop before shared restart");
    }
}

static void PreventSleepTracksTasksAndReleasesNativeState()
{
    if (!OperatingSystem.IsWindows()) return;
    Assert(Avalonia.Threading.Dispatcher.UIThread.CheckAccess(), "power test must use the UI thread");
    static void AssertPowerState(bool expected, string stage)
    {
        Assert(SystemSleepHelper.IsPreventingSleep == expected, $"incorrect power state: {stage}");
        var previous = NativePowerTest.SetThreadExecutionState(expected ? 0x80000003 : 0x80000000);
        Assert((previous & 3) == (expected ? 3u : 0u), $"incorrect native power flags: {stage}, {previous:x}");
    }

    static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("power lifecycle did not finish on the UI thread");
            Thread.Sleep(1);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    var configPath = MFAAvalonia.Configuration.GlobalConfiguration.ConfigPath;
    var original = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
    var config = MFAAvalonia.Configuration.ConfigurationManager.Current.Config;
    var hadLegacy = config.TryGetValue("PreventSleep", out var legacy);
    var scopes = new List<IDisposable>();
    try
    {
        config["PreventSleep"] = true;
        MFAAvalonia.Configuration.GlobalConfiguration.SetValue("PreventSleep", "");
        Assert(SystemSleepHelper.GetPreventSleepSetting(), "legacy setting must remain readable");
        SystemSleepHelper.SavePreventSleepSetting(false);
        Assert(!SystemSleepHelper.GetPreventSleepSetting(), "global false must override legacy true");
        SystemSleepHelper.SavePreventSleepSetting(true);
        Assert(SystemSleepHelper.GetPreventSleepSetting(), "enabled setting must persist");
        Assert(!SystemSleepHelper.IsPreventingSleep, "an enabled preference must not keep an idle application awake");
        SystemSleepHelper.ApplyPreventSleep();
        AssertPowerState(false, "idle application startup");

        var first = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult();
        scopes.Add(first);
        AssertPowerState(true, "first task started");
        var queue = new MFAAvalonia.Helper.ValueType.ObservableQueue<int>();
        queue.Enqueue(1);
        queue.Dequeue();
        AssertPowerState(true, "last task is executing after dequeue");

        var second = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult();
        scopes.Add(second);
        first.Dispose();
        first.Dispose();
        AssertPowerState(true, "another task remains after repeated disposal");
        SystemSleepHelper.SavePreventSleepSetting(false);
        AssertPowerState(false, "disabled during execution");
        SystemSleepHelper.SavePreventSleepSetting(true);
        AssertPowerState(true, "enabled during execution");
        second.Dispose();
        AssertPowerState(false, "all tasks completed");
        Assert(SystemSleepHelper.GetPreventSleepSetting(), "task completion must preserve the saved preference");

        SystemSleepHelper.SavePreventSleepSetting(false);
        using (var disabledTask = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult())
            AssertPowerState(false, "task started with preference disabled");
        SystemSleepHelper.SavePreventSleepSetting(true);
        foreach (var outcome in new[] { "completed", "stopped", "failed" })
        {
            try
            {
                using var task = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult();
                AssertPowerState(true, $"task running before {outcome}");
                if (outcome == "stopped") throw new OperationCanceledException();
                if (outcome == "failed") throw new ApplicationException("simulated task failure");
            }
            catch (OperationCanceledException) when (outcome == "stopped") { }
            catch (ApplicationException) when (outcome == "failed") { }
            AssertPowerState(false, $"released after {outcome}");
        }

        var executeTasks = typeof(MFAAvalonia.Extensions.MaaFW.MaaProcessor)
            .GetMethod("ExecuteTasks", BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var outcome in new[] { "completed", "stopped", "failed" })
        {
            var processor = new MFAAvalonia.Extensions.MaaFW.MaaProcessor($"power-test-{Guid.NewGuid():N}");
            try
            {
                // 测试只执行真实队列循环，隔离需要完整主窗口的通知订阅。
                processor.TaskQueue.CountChanged = null;
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                processor.TaskQueue.Enqueue(new MFAAvalonia.Helper.ValueType.MFATask
                {
                    Name = "Power lifecycle test",
                    Action = () => completion.Task,
                });
                var execution = (Task)executeTasks.Invoke(processor, [CancellationToken.None])!;
                Assert(processor.TaskQueue.Count == 0 && !execution.IsCompleted,
                    "last dequeued task must still be executing");
                Assert(TaskMaintenanceCoordinator.Shared.TryBeginMaintenance(() => false) == null,
                    "last dequeued production task allowed catalog maintenance");
                AssertPowerState(true, $"real execution loop waiting before {outcome}");
                if (outcome == "completed") completion.SetResult();
                else if (outcome == "stopped") completion.SetCanceled();
                else completion.SetException(new ApplicationException("simulated execution failure"));
                PumpUntil(() => execution.IsCompleted && !SystemSleepHelper.IsPreventingSleep);
                execution.GetAwaiter().GetResult();
                AssertPowerState(false, $"real execution loop ended with {outcome}");
                Assert(!TaskMaintenanceCoordinator.Shared.IsBusy, "production task leaked catalog lease");
            }
            finally
            {
                processor.Dispose();
            }
        }

        using (var maintenance = TaskMaintenanceCoordinator.Shared.TryBeginMaintenance(() => false)!)
        using (var cancel = new CancellationTokenSource())
        {
            var processor = new MFAAvalonia.Extensions.MaaFW.MaaProcessor($"maintenance-wait-{Guid.NewGuid():N}");
            processor.TaskQueue.CountChanged = null;
            var called = false;
            processor.TaskQueue.Enqueue(new MFAAvalonia.Helper.ValueType.MFATask
            { Name = "Canceled maintenance wait", Action = () => { called = true; return Task.CompletedTask; } });
            var execution = (Task)executeTasks.Invoke(processor, [cancel.Token])!;
            Assert(!execution.IsCompleted && processor.TaskQueue.Count == 1, "production task did not await maintenance");
            cancel.Cancel();
            PumpUntil(() => execution.IsCompleted);
            execution.GetAwaiter().GetResult();
            Assert(!called && (MFAAvalonia.Helper.ValueType.MFATask.MFATaskStatus)typeof(MFAAvalonia.Extensions.MaaFW.MaaProcessor).GetField("Status", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)! == MFAAvalonia.Helper.ValueType.MFATask.MFATaskStatus.STOPPED,
                "canceling maintenance wait ran input or marked business failure");
            processor.Dispose();
        }
        Assert(!TaskMaintenanceCoordinator.Shared.IsBusy, "canceled production wait leaked lease");
        var workerScope = Task.Run(() => SystemSleepHelper.BeginTaskExecutionAsync());
        PumpUntil(() => workerScope.IsCompleted);
        var acquiredOnUi = workerScope.GetAwaiter().GetResult();
        scopes.Add(acquiredOnUi);
        AssertPowerState(true, "worker task acquisition applied on UI thread");
        Task.Run(acquiredOnUi.Dispose).GetAwaiter().GetResult();
        PumpUntil(() => !SystemSleepHelper.IsPreventingSleep);
        AssertPowerState(false, "worker task completion released on UI thread");

        var pending = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult();
        scopes.Add(pending);
        Task.Run(() => SystemSleepHelper.SavePreventSleepSetting(true)).GetAwaiter().GetResult();
        SystemSleepHelper.SavePreventSleepSetting(false);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AssertPowerState(false, "queued old preference cannot override the latest disabled state");
        SystemSleepHelper.SavePreventSleepSetting(true);
        AssertPowerState(true, "task still active before shutdown");
        var delayedTask = Task.Run(() => SystemSleepHelper.BeginTaskExecutionAsync());
        SystemSleepHelper.Shutdown();
        AssertPowerState(false, "application shutdown");
        PumpUntil(() => delayedTask.IsCompleted);
        using (var lateWorkerTask = delayedTask.GetAwaiter().GetResult())
            AssertPowerState(false, "queued worker cannot reacquire after shutdown");
        using (var lateTask = SystemSleepHelper.BeginTaskExecutionAsync().GetAwaiter().GetResult())
            AssertPowerState(false, "late task cannot reacquire after shutdown");
        pending.Dispose();
        AssertPowerState(false, "late completion cannot reacquire after shutdown");
        Assert(SystemSleepHelper.GetPreventSleepSetting(), "shutdown must preserve the saved preference");
    }
    finally
    {
        foreach (var scope in scopes) scope.Dispose();
        SystemSleepHelper.SavePreventSleepSetting(false);
        if (hadLegacy) config["PreventSleep"] = legacy!;
        else config.Remove("PreventSleep");
        if (original != null) File.WriteAllBytes(configPath, original);
        else if (File.Exists(configPath)) File.Delete(configPath);
    }
}

static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (!condition())
    {
        if (DateTime.UtcNow >= deadline)
            throw new TimeoutException("condition was not reached");
        await Task.Delay(10);
    }
}

static async Task DebouncesToLatestChangeAsync()
{
    var calls = 0;
    using var action = new DebouncedAsyncAction(
        () =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        },
        TimeSpan.FromMilliseconds(50));

    action.Schedule();
    await Task.Delay(10);
    action.Schedule();
    await Task.Delay(10);
    action.Schedule();
    await WaitUntilAsync(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(1));
    await Task.Delay(80);
    Assert(calls == 1, $"debounce expected one save, got {calls}");
}

static async Task SerializesChangesArrivingDuringSaveAsync()
{
    var calls = 0;
    var active = 0;
    var maximumActive = 0;
    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var action = new DebouncedAsyncAction(
        async () =>
        {
            var currentCall = Interlocked.Increment(ref calls);
            var nowActive = Interlocked.Increment(ref active);
            maximumActive = Math.Max(maximumActive, nowActive);
            if (currentCall == 1)
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            }
            Interlocked.Decrement(ref active);
        },
        TimeSpan.FromMilliseconds(20));

    action.Schedule();
    await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
    action.Schedule();
    await Task.Delay(50);
    releaseFirst.SetResult();
    await WaitUntilAsync(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(1));
    Assert(maximumActive == 1, $"saves overlapped: max active {maximumActive}");
}

static async Task RetriesOnceAsync()
{
    var attempts = 0;
    var failures = 0;
    using var action = new DebouncedAsyncAction(
        () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new IOException("transient");
            return Task.CompletedTask;
        },
        TimeSpan.FromMilliseconds(10),
        _ =>
        {
            Interlocked.Increment(ref failures);
            return Task.CompletedTask;
        });

    action.Schedule();
    await WaitUntilAsync(() => Volatile.Read(ref attempts) == 2, TimeSpan.FromSeconds(1));
    Assert(failures == 0, "successful retry reported a terminal failure");
}

static async Task ReportsTerminalFailureAfterRetryAsync()
{
    var attempts = 0;
    var failures = 0;
    using var action = new DebouncedAsyncAction(
        () =>
        {
            Interlocked.Increment(ref attempts);
            throw new IOException("persistent");
        },
        TimeSpan.FromMilliseconds(10),
        _ =>
        {
            Interlocked.Increment(ref failures);
            return Task.CompletedTask;
        });

    action.Schedule();
    await WaitUntilAsync(() => Volatile.Read(ref failures) == 1, TimeSpan.FromSeconds(1));
    Assert(attempts == 2, $"expected two attempts, got {attempts}");
}

static async Task CancelPreventsPendingSaveAsync()
{
    var calls = 0;
    using var action = new DebouncedAsyncAction(
        () =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        },
        TimeSpan.FromMilliseconds(100));
    action.Schedule();
    action.Cancel();
    await Task.Delay(180);
    Assert(calls == 0, "cancelled save still ran");
}

static void LiveBoostTargetPreservesDefaultsZeroAndAutoSaveBoundary()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var model = new PerformanceProfileSettingsUserControlModel();
    var load = type.GetMethod("LoadLiveBoostTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var save = (DebouncedAsyncAction)type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
    Assert(model.LiveBoostTarget == 3 && model.LiveBoostSettingsEnabled, "new live boost settings must default enabled and 3");
    load.Invoke(model, [new JObject()]);
    Assert(model.LiveBoostTarget == 3 && model.LiveBoostSettingsEnabled, "old settings must default enabled and 3");
    load.Invoke(model, [new JObject { ["live_boost_target"] = 0 }]);
    Assert(model.LiveBoostTarget == 0 && ((JObject)capture.Invoke(model, null)!).Value<int>("live_boost_target") == 0,
        "explicit zero lost during load/capture");
    load.Invoke(model, [new JObject { ["live_boost_settings_enabled"] = false, ["live_boost_target"] = 0 }]);
    Assert(!model.LiveBoostSettingsEnabled && model.LiveBoostTarget == 0,
        "disabled live boost settings lost retained target");
    foreach (var bad in new JToken[] { new JValue(0), new JValue("false"), JValue.CreateNull() })
    {
        try
        {
            load.Invoke(model, [new JObject { ["live_boost_settings_enabled"] = bad, ["live_boost_target"] = 3 }]);
            throw new InvalidOperationException("invalid live boost switch accepted");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
        Assert(!model.LiveBoostSettingsEnabled && model.LiveBoostTarget == 0 && pending.GetValue(model) == null,
            "bad switch load partially changed settings or scheduled a save");
    }
    foreach (var bad in new JToken[] { new JValue(true), new JValue(1.0), new JValue("3"), new JValue(4), JValue.CreateNull() })
    {
        try
        {
            load.Invoke(model, [new JObject { ["live_boost_settings_enabled"] = true, ["live_boost_target"] = bad }]);
            throw new InvalidOperationException("invalid live boost target accepted");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
        Assert(!model.LiveBoostSettingsEnabled && model.LiveBoostTarget == 0 && pending.GetValue(model) == null, "bad load overwrote or saved default");
    }
    loaded.SetValue(model, true);
    model.LiveBoostSettingsEnabled = true;
    model.LiveBoostSettingsEnabled = false;
    model.LiveBoostTarget = 3;
    model.LiveBoostTarget = 0;
    model.SkipResultCheck = true;
    Assert(((JObject)pending.GetValue(model)!).Value<int>("live_boost_target") == 0
        && ((JObject)pending.GetValue(model)!).Value<bool>("live_boost_settings_enabled") == false,
        "auto-save capture lost zero live boost target");
    save.Cancel();
    var restored = new PerformanceProfileSettingsUserControlModel();
    load.Invoke(restored, [(JObject)capture.Invoke(model, null)!]);
    Assert(restored.LiveBoostTarget == 0 && !restored.LiveBoostSettingsEnabled, "live boost settings did not survive capture/reload");
}

static void HighResolutionOptionRoundtripsAndHonoursAutoSaveBoundary()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var model = new PerformanceProfileSettingsUserControlModel();
    var load = type.GetMethod("LoadHighResolutionOption", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var save = (DebouncedAsyncAction)type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
    try
    {
        Assert(!model.HighResolutionEnabled, "high resolution must default off");
        foreach (var runtime in new JObject?[] { null, new() })
        {
            model.HighResolutionEnabled = true;
            load.Invoke(model, [runtime]);
            Assert(!model.HighResolutionEnabled, "old configuration must retain 720p defaults");
        }
        foreach (var enabled in new[] { true, false, true })
        {
            load.Invoke(model, [new JObject { ["high_resolution_enabled"] = enabled }]);
            var snapshot = (JObject)capture.Invoke(model, null)!;
            Assert(snapshot["high_resolution_enabled"]?.Type == JTokenType.Boolean
                && snapshot.Value<bool>("high_resolution_enabled") == enabled, "high resolution capture lost boolean");
            var restored = new PerformanceProfileSettingsUserControlModel();
            load.Invoke(restored, [snapshot]);
            Assert(restored.HighResolutionEnabled == enabled, "high resolution save/reload lost value");
        }
        Assert(pending.GetValue(model) == null, "unloaded settings must never auto-save defaults");
        foreach (var invalid in new JToken[] { new JValue(1), new JValue("false"), JValue.CreateNull(), new JObject() })
        {
            try
            {
                load.Invoke(model, [new JObject { ["high_resolution_enabled"] = invalid }]);
                throw new InvalidOperationException("invalid high resolution switch accepted");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
            Assert(model.HighResolutionEnabled && pending.GetValue(model) == null,
                "invalid high resolution load changed or saved settings");
        }
        loaded.SetValue(model, true);
        model.HighResolutionEnabled = false;
        Assert(((JObject)pending.GetValue(model)!).Value<bool>("high_resolution_enabled") == false,
            "disabling high resolution did not schedule automatic save");
        model.HighResolutionEnabled = true;
        model.SkipResultCheck = true;
        Assert(((JObject)pending.GetValue(model)!).Value<bool>("high_resolution_enabled"),
            "saving another setting lost high resolution choice");
        save.Cancel();
        pending.SetValue(model, null);
        loaded.SetValue(model, false);
        model.HighResolutionEnabled = false;
        Assert(pending.GetValue(model) == null, "failed load gate allowed high resolution auto-save");
        foreach (var (match, text) in new (bool?, string)[] { (true, "匹配"), (false, "不匹配"), (null, "运行时核验") })
        {
            var item = new PerformanceProfileItem(new JObject { ["environment_match"] = match });
            Assert(item.EnvironmentMatchText == text, "profile environment match display changed semantics");
        }
    }
    finally { save.Cancel(); }
}

static void RuntimeOptionsExcludeRemovedProcessCleanupSwitch()
{
    var model = new PerformanceProfileSettingsUserControlModel();
    var nativeSwitch = typeof(PerformanceProfileSettingsUserControlModel).GetProperty(
        "NativeRealtimeEnabled");
    Assert(nativeSwitch != null, "native realtime switch property missing");
    Assert(
        nativeSwitch!.GetValue(model) is false,
        "native realtime switch must default to disabled");
    var capture = typeof(PerformanceProfileSettingsUserControlModel).GetMethod(
        "CaptureRuntimeOptions",
        BindingFlags.Instance | BindingFlags.NonPublic);
    Assert(capture != null, "CaptureRuntimeOptions method missing");
    var options = (JObject?)capture!.Invoke(model, null);
    Assert(options != null, "runtime options capture returned null");
    Assert(
        !options!.ContainsKey("skip_process_conflict_cleanup"),
        "removed process cleanup switch must not be captured");
    Assert(typeof(PerformanceProfileSettingsUserControlModel).GetProperty("SkipProcessConflictCleanup") == null,
        "removed process cleanup switch must not be exposed");
    Assert(
        options.Value<bool>("skip_result_check") == false,
        "result check switch must default to false");
    var resultSwitch = typeof(PerformanceProfileSettingsUserControlModel).GetProperty(
        "SkipResultCheck");
    Assert(resultSwitch != null, "result check switch property missing");
    resultSwitch!.SetValue(model, true);
    var enabledOptions = (JObject?)capture.Invoke(model, null);
    Assert(
        enabledOptions?.Value<bool>("skip_result_check") == true,
        "result check switch was not captured after it changed");
    Assert(model.PlayFailureRetryCount == 1, "retry count default must remain one");
    model.PlayFailureRetryCount = 99;
    var retryOptions = (JObject?)capture.Invoke(model, null);
    Assert(retryOptions?.Value<int>("play_failure_retry_count") == 99,
        "maximum retry count was not captured");
    Assert(
        options["native_realtime_enabled"]?.Type == JTokenType.Boolean
        && options.Value<bool>("native_realtime_enabled") == false,
        "native realtime option must be captured and default to false");
    Assert(
        options.Value<bool>("note_speed_settings_enabled"),
        "note speed settings must default to enabled");
    Assert(
        options["game_effect_settings_enabled"] == null
        && options["note_skin_type"] == null
        && options["tap_effect"] == null
        && options["judgement_assist_effect"] == null,
        "removed game effect options must not be persisted");
    Assert(
        options["life_safety_enabled"] == null
        && options["life_exit_threshold"] == null
        && options["rehearsal_ignore_life_safety"] == null,
        "removed life protection options must not be persisted");
}

static async Task RefreshRetryDoesNotDuplicatePendingSaveAsync()
{
    var started = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    var calls = 0;
    using var action = new DebouncedAsyncAction(async () =>
    {
        Interlocked.Increment(ref calls);
        started.TrySetResult();
        await release.Task;
    }, TimeSpan.FromMilliseconds(10));
    action.Schedule();
    // 等待期间和执行期间的刷新都不得重复保存或重复进入 Profile 确认。
    for (var i = 0; i < 5; i++) action.ScheduleIfIdle();
    await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
    for (var i = 0; i < 5; i++) action.ScheduleIfIdle();
    release.SetResult();
    await Task.Delay(100);
    Assert(calls == 1, "refresh duplicated pending or in-flight save");
    action.ScheduleIfIdle();
    await WaitUntilAsync(() => calls == 2, TimeSpan.FromSeconds(2));
}

static void NativeExperimentalOptionsKeepBooleanAndSaveBoundaries()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var model = new PerformanceProfileSettingsUserControlModel();
    var load = type.GetMethod("LoadNativeExperimentalOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    load.Invoke(model, [new JObject()]);
    Assert(!model.NativeLifeFeedbackEnabled && !model.NativeWaitJitterFilterEnabled,
        "missing experiment options must default false");
    foreach (var early in new[] { false, true })
    foreach (var life in new[] { false, true })
    foreach (var wait in new[] { false, true })
    {
        load.Invoke(model, [new JObject { ["native_life_feedback_enabled"] = life,
            ["native_wait_jitter_filter_enabled"] = wait, ["native_early_start_enabled"] = early }]);
        model.NativeRealtimeEnabled = false;
        var snapshot = (JObject)capture.Invoke(model, null)!;
        Assert(snapshot.Value<bool>("native_life_feedback_enabled") == life
            && snapshot.Value<bool>("native_wait_jitter_filter_enabled") == wait
            && snapshot["native_early_start_enabled"] == null,
            "capture or disabling Native lost an experimental choice");
    }
    Assert(type.GetProperty("NativeEarlyStartEnabled") == null, "retired first-note switch remains visible to binding");
    load.Invoke(model, [new JObject { ["native_life_feedback_enabled"] = true,
        ["native_wait_jitter_filter_enabled"] = true, ["native_early_start_enabled"] = "legacy" }]);
    Assert(((JObject)capture.Invoke(model, null)!)["native_early_start_enabled"] == null,
        "retired first-note option was written back");
    Assert(pending.GetValue(model) == null, "unloaded experiments must not auto-save defaults");
    try
    {
        load.Invoke(model, [new JObject { ["native_life_feedback_enabled"] = "false",
            ["native_wait_jitter_filter_enabled"] = false, ["native_early_start_enabled"] = true }]);
        throw new InvalidOperationException("string experiment option was accepted");
    }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
    Assert(model.NativeLifeFeedbackEnabled && model.NativeWaitJitterFilterEnabled,
        "invalid load partially replaced the saved experiment choices");
    loaded.SetValue(model, true);
    model.SkipResultCheck = true;
    var saved = (JObject)pending.GetValue(model)!;
    Assert(saved.Value<bool>("native_life_feedback_enabled") && saved.Value<bool>("native_wait_jitter_filter_enabled"),
        "full replacement save lost experiment fields");
    ((DebouncedAsyncAction)type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!
        .GetValue(model)!).Cancel();
}

static void NativeFeedbackInitialStepValidatesAndAutoSaves()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var model = new PerformanceProfileSettingsUserControlModel();
    var load = type.GetMethod("LoadNativeExperimentalOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var autoSave = (DebouncedAsyncAction)type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!;
    load.Invoke(model, [new JObject()]);
    Assert(model.NativeLifeFeedbackInitialStepMs == 45, "old settings must default initial step to 45 ms");
    foreach (var step in new[] { 30, 37, 45 })
    {
        load.Invoke(model, [new JObject { ["native_life_feedback_enabled"] = true,
            ["native_life_feedback_initial_step_ms"] = step }]);
        var snapshot = (JObject)capture.Invoke(model, null)!;
        Assert(snapshot.Value<int>("native_life_feedback_initial_step_ms") == step,
            "initial step was not captured as an integer");
        var reloaded = new PerformanceProfileSettingsUserControlModel();
        load.Invoke(reloaded, [snapshot]);
        Assert(reloaded.NativeLifeFeedbackInitialStepMs == step && reloaded.NativeLifeFeedbackEnabled,
            "initial step save/reload lost a value");
    }
    Assert(pending.GetValue(model) == null, "unloaded initial step edits must not auto-save defaults");
    foreach (var bad in new JToken[] { new JValue(true), new JValue("37"), new JValue(37.0), new JValue(29),
        new JValue(46), new JValue(long.MaxValue), JValue.CreateNull(), new JObject() })
    {
        try
        {
            load.Invoke(model, [new JObject { ["native_life_feedback_enabled"] = false,
                ["native_life_feedback_initial_step_ms"] = bad }]);
            throw new InvalidOperationException("invalid initial step accepted: " + bad);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
        Assert(model.NativeLifeFeedbackEnabled && model.NativeLifeFeedbackInitialStepMs == 45,
            "invalid initial step partially replaced the saved group");
    }
    loaded.SetValue(model, true);
    model.NativeLifeFeedbackInitialStepMs = 37;
    var saved = (JObject)pending.GetValue(model)!;
    Assert(saved.Value<int>("native_life_feedback_initial_step_ms") == 37,
        "initial step edit did not schedule runtime auto-save");
    model.NativeRealtimeEnabled = false;
    model.NativeLifeFeedbackEnabled = false;
    Assert(((JObject)pending.GetValue(model)!).Value<int>("native_life_feedback_initial_step_ms") == 37,
        "disabled Native or feedback lost the preferred initial step");
    autoSave.Cancel();
}

static void RandomGreatOptionsRoundtripValidateAndPreserveAutoSaveBoundary()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var model = new PerformanceProfileSettingsUserControlModel();
    var load = type.GetMethod("LoadRandomGreatOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    load.Invoke(model, [new JObject()]);
    Assert(!model.NativeRandomGreatEnabled && model.NativeRandomGreatBasePercent == 2m
        && model.NativeRandomGreatLevelStart == 26 && model.NativeRandomGreatPerLevelPercent == 1m
        && model.NativeRandomGreatMaxPercent == 10m && model.NativeRandomGreatOffsetMs == 60,
        "old settings must default random GREAT off with documented numeric values");
    load.Invoke(model, [new JObject { ["native_random_great_offset_ms"] = 45 }]);
    Assert(model.NativeRandomGreatOffsetMs == 45, "explicit legacy random GREAT offset must remain unchanged");
    var options = new JObject { ["native_random_great_enabled"] = true,
        ["native_random_great_base_percent"] = 3.5m,
        ["native_random_great_level_start"] = 25, ["native_random_great_per_level_percent"] = .5m,
        ["native_random_great_max_percent"] = 7m, ["native_random_great_offset_ms"] = 50 };
    load.Invoke(model, [options]);
    model.NativeRealtimeEnabled = false;
    var snapshot = (JObject)capture.Invoke(model, null)!;
    foreach (var field in options.Properties())
        Assert(JToken.DeepEquals(snapshot[field.Name], field.Value), "capture or disabling Native lost random GREAT field " + field.Name);
    var reloaded = new PerformanceProfileSettingsUserControlModel();
    load.Invoke(reloaded, [snapshot]);
    Assert(reloaded.NativeRandomGreatEnabled && reloaded.NativeRandomGreatBasePercent == 3.5m
        && reloaded.NativeRandomGreatOffsetMs == 50, "random GREAT save/reload lost values");
    Assert(pending.GetValue(model) == null, "unloaded random GREAT edits must not auto-save defaults");
    foreach (var (key, bad) in new (string, JToken)[] {
        ("native_random_great_enabled", new JValue("false")), ("native_random_great_enabled", new JValue(1)),
        ("native_random_great_base_percent", new JValue(true)), ("native_random_great_base_percent", new JValue("2")),
        ("native_random_great_base_percent", new JValue(double.NaN)), ("native_random_great_base_percent", new JValue(double.PositiveInfinity)),
        ("native_random_great_base_percent", new JValue(21)), ("native_random_great_per_level_percent", new JValue(-1)),
        ("native_random_great_max_percent", new JValue(21)), ("native_random_great_level_start", new JValue(26.0)),
        ("native_random_great_level_start", new JValue(0)), ("native_random_great_offset_ms", new JValue(45.0)),
        ("native_random_great_offset_ms", new JValue(34)), ("native_random_great_offset_ms", new JValue(61)) })
    {
        var invalid = (JObject)options.DeepClone();
        invalid["native_random_great_base_percent"] = 1m;
        invalid.Remove(key);
        invalid[key] = bad;
        try
        {
            load.Invoke(model, [invalid]);
            throw new InvalidOperationException("invalid random GREAT option accepted: " + key);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
        Assert(model.NativeRandomGreatBasePercent == 3.5m && model.NativeRandomGreatOffsetMs == 50,
            "invalid grouped load partially replaced random GREAT choices");
    }
    loaded.SetValue(model, true);
    model.SkipResultCheck = true;
    var saved = (JObject)pending.GetValue(model)!;
    foreach (var field in options.Properties())
        Assert(JToken.DeepEquals(saved[field.Name], field.Value), "full runtime save lost random GREAT field " + field.Name);
    model.NativeRandomGreatOffsetMs = 55;
    Assert(((JObject)pending.GetValue(model)!).Value<int>("native_random_great_offset_ms") == 55,
        "random GREAT numeric edit did not schedule a full runtime save");
    foreach (var obsolete in new JToken[] { new JValue(true), new JValue(false), new JValue("broken"), new JValue(1), new JObject(), JValue.CreateNull() })
    {
        var legacy = (JObject)options.DeepClone();
        legacy["native_random_great_feedback_guard_enabled"] = obsolete;
        load.Invoke(model, [legacy]);
        var migrated = (JObject)capture.Invoke(model, null)!;
        Assert(migrated["native_random_great_feedback_guard_enabled"] == null,
            "obsolete feedback guard must be ignored and absent from new snapshots");
        Assert(model.NativeRandomGreatEnabled && model.NativeRandomGreatOffsetMs == 50,
            "obsolete feedback guard damaged valid random GREAT options");
    }
    ((DebouncedAsyncAction)type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(model)!).Cancel();
}

static void CooperativeLoadingGuardIsVisibleAndPreservesAutoSaveBoundary()
{
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var property = type.GetProperty("CooperativeMemberLoadingGuardEnabled");
    Assert(property != null, "cooperative loading guard switch property missing");
    var model = new PerformanceProfileSettingsUserControlModel();
    Assert(property!.GetValue(model) is true, "cooperative loading guard must default to enabled");
    var capture = type.GetMethod("CaptureRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var pending = type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loaded = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var load = type.GetMethod("LoadCooperativeMemberLoadingGuard", BindingFlags.Instance | BindingFlags.NonPublic)!;
    load.Invoke(model, [new JObject()]);
    Assert(property.GetValue(model) is true, "old runtime settings must enable guard when field is absent");
    load.Invoke(model, [new JObject { ["cooperative_member_loading_guard_enabled"] = false }]);
    Assert(property.GetValue(model) is false, "saved false must survive loading");
    try
    {
        load.Invoke(model, [new JObject { ["cooperative_member_loading_guard_enabled"] = "false" }]);
        throw new InvalidOperationException("non-boolean loading guard was accepted");
    }
    catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
    property.SetValue(model, false);
    Assert(pending.GetValue(model) == null, "unloaded or failed settings must not auto-save defaults");
    Assert(((JObject)capture.Invoke(model, null)!).Value<bool>("cooperative_member_loading_guard_enabled") == false,
        "disabled loading guard missing from captured settings");
    loaded.SetValue(model, true);
    property.SetValue(model, true);
    property.SetValue(model, false);
    model.SkipResultCheck = true;
    Assert(((JObject)pending.GetValue(model)!).Value<bool>("cooperative_member_loading_guard_enabled") == false,
        "changing another switch must preserve disabled loading guard");
    // 只验证队列捕获，避免单元测试触发部署目录的真实持久化。
    var autoSave = type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!;
    ((DebouncedAsyncAction)autoSave.GetValue(model)!).Cancel();
}

static async Task ProfileManagerPipeUsesUtf8IndependentlyOfConsoleAsync()
{
    var python = Environment.GetEnvironmentVariable("MAABANGDREAM_TEST_PYTHON");
    var projectRoot = Environment.GetEnvironmentVariable("MAABANGDREAM_TEST_PROJECT_ROOT");
    if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(projectRoot)) return;
    var root = Path.Combine(projectRoot, ".local", "mfa-profile-pipe-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var scriptPath = Path.Combine(root, "pipe_fixture.py");
    var configPath = Path.Combine(AppContext.BaseDirectory, "profile-manager.json");
    var originalConfig = File.Exists(configPath) ? await File.ReadAllBytesAsync(configPath) : null;
    var originalOutput = Console.OutputEncoding;
    var originalPythonIo = Environment.GetEnvironmentVariable("PYTHONIOENCODING");
    var originalPythonUtf8 = Environment.GetEnvironmentVariable("PYTHONUTF8");
    const string text = "天下トーイツAtoZ☆ 中文 \"引号\" \\路径";
    try
    {
        // 走真实子进程和 JSON 管道；独立固定父控制台与继承环境，避免测试宿主的 UTF-8 掩盖缺陷。
        await File.WriteAllTextAsync(scriptPath, """
            import json
            import os
            import sys
            import time
            request = json.load(sys.stdin)
            if request.get("operation") in ("blocked-stdout", "blocked-stderr"):
                with open(request["pid_path"], "w", encoding="utf-8") as pid_file:
                    pid_file.write(str(os.getpid()))
                stream = sys.stdout if request["operation"] == "blocked-stdout" else sys.stderr
                stream.buffer.write(b"\xff" + b"x" * (1024 * 1024))
                stream.buffer.flush()
                time.sleep(60)
                raise SystemExit(0)
            if request.get("operation") == "invalid-utf8":
                sys.stdout.buffer.write(b"\xff")
                raise SystemExit(0)
            if request.get("operation") == "stderr":
                sys.stderr.write(request["text"])
                print(json.dumps({"ok": False}, ensure_ascii=False))
                raise SystemExit(1)
            response = {"ok": True, "result": {
                "game_terminal_reason": "☆", "cancelled_pending_commands": 0,
                "text": request["text"], "stdin_encoding": sys.stdin.encoding,
                "stdout_encoding": sys.stdout.encoding, "stderr_encoding": sys.stderr.encoding}}
            payload = json.dumps(response, ensure_ascii=False)
            if request.get("operation") == "utf8-output":
                sys.stdout.buffer.write(payload.encode("utf-8"))
            else:
                sys.stdout.write(payload)
            """, new UTF8Encoding(false));
        await File.WriteAllTextAsync(configPath, new JObject
        {
            ["child_exec"] = python,
            ["child_args"] = new JArray("-B", scriptPath)
        }.ToString());
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        foreach (var parentEncoding in new[] { Encoding.GetEncoding(936), new UTF8Encoding(false) })
        foreach (var inheritedPythonIo in new[] { "cp936", "utf-8" })
        {
            Console.OutputEncoding = parentEncoding;
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", inheritedPythonIo);
            Environment.SetEnvironmentVariable("PYTHONUTF8", "0");
            foreach (var operation in new[] { "utf8-output", "ordinary-output" })
            {
                var requestText = operation == "utf8-output" ? "ascii probe" : text;
                var result = await ProfileManagerClient.InvokeAsync(new JObject
                {
                    ["operation"] = operation,
                    ["text"] = requestText
                });
                Assert(result.Value<string>("game_terminal_reason") == "☆"
                    && result.Value<int>("cancelled_pending_commands") == 0,
                    "response decoding consumed the closing JSON quote after a UTF-8 star");
                Assert(result.Value<string>("text") == requestText, "UTF-8 request/response text changed");
                foreach (var stream in new[] { "stdin_encoding", "stdout_encoding", "stderr_encoding" })
                    Assert(result.Value<string>(stream)?.Replace("-", "").ToLowerInvariant() == "utf8",
                        $"Python {stream} inherited a system encoding");
            }
            try
            {
                await ProfileManagerClient.InvokeAsync(new JObject { ["operation"] = "stderr", ["text"] = text });
                throw new InvalidOperationException("failed child process was accepted");
            }
            catch (InvalidOperationException ex) when (ex.Message == text) { }
        }
        try
        {
            await ProfileManagerClient.InvokeAsync(new JObject { ["operation"] = "invalid-utf8" });
            throw new InvalidOperationException("invalid UTF-8 child output was accepted");
        }
        catch (DecoderFallbackException) { }
        foreach (var operation in new[] { "blocked-stdout", "blocked-stderr" })
        {
            var pidPath = Path.Combine(root, operation + ".pid");
            var elapsed = Stopwatch.StartNew();
            try
            {
                await ProfileManagerClient.InvokeAsync(new JObject
                {
                    ["operation"] = operation,
                    ["pid_path"] = pidPath
                });
                throw new InvalidOperationException("invalid UTF-8 writer was accepted");
            }
            catch (DecoderFallbackException) { }
            Assert(elapsed.Elapsed < TimeSpan.FromSeconds(5), "decoder failure waited for the process timeout");
            var pid = int.Parse(await File.ReadAllTextAsync(pidPath));
            try
            {
                using var child = Process.GetProcessById(pid);
                Assert(child.HasExited, "decoder failure left the pipe writer running");
            }
            catch (ArgumentException) { }
        }
    }
    finally
    {
        Console.OutputEncoding = originalOutput;
        Environment.SetEnvironmentVariable("PYTHONIOENCODING", originalPythonIo);
        Environment.SetEnvironmentVariable("PYTHONUTF8", originalPythonUtf8);
        if (originalConfig != null) await File.WriteAllBytesAsync(configPath, originalConfig);
        else File.Delete(configPath);
    }
    Console.WriteLine("Profile manager real UTF-8 pipe matrix passed: " + root);
}

static async Task CooperativeLoadingGuardPersistsThroughProfileManagerAsync()
{
    var python = Environment.GetEnvironmentVariable("MAABANGDREAM_TEST_PYTHON");
    var projectRoot = Environment.GetEnvironmentVariable("MAABANGDREAM_TEST_PROJECT_ROOT");
    if (string.IsNullOrEmpty(python) || string.IsNullOrEmpty(projectRoot)) return;
    // 使用真实管理器和隔离的 selection 文件，不读取或覆盖用户 Profile。
    var root = Path.Combine(projectRoot, ".local", "mfa-guard-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var selectionPath = Path.Combine(root, "selection.json");
    var configPath = Path.Combine(AppContext.BaseDirectory, "profile-manager.json");
    var originalConfig = File.Exists(configPath) ? await File.ReadAllBytesAsync(configPath) : null;
    var type = typeof(PerformanceProfileSettingsUserControlModel);
    var autoSaveField = type.GetField("_runtimeAutoSave", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var loadedField = type.GetField("_runtimeOptionsLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var models = new List<PerformanceProfileSettingsUserControlModel>();
    try
    {
        var code = "import sys; sys.path.insert(0,sys.argv[1]); import agent.profile_manager as m; "
                   + "original=m.handle_request; m.handle_request=lambda request: original(request,root=sys.argv[2]); "
                   + "raise SystemExit(m.main())";
        await File.WriteAllTextAsync(configPath, new JObject
        {
            ["child_exec"] = python,
            ["child_args"] = new JArray("-c", code, projectRoot, root),
            ["artifact_paths"] = new JObject { ["profiles"] = root },
            ["chart_sync"] = new JObject { ["manifest_path"] = Path.Combine(root, "manifest.json") }
        }.ToString());
        // 首次挂载失败后修复文件，另一个分类重新挂载应重试，而不是复用已结束的失败任务。
        await File.WriteAllTextAsync(selectionPath, "broken first selection");
        var firstReadFailed = new PerformanceProfileSettingsUserControlModel();
        models.Add(firstReadFailed);
        try { await firstReadFailed.EnsureLoadedAsync(); }
        catch (InvalidOperationException) when (firstReadFailed.StatusText.StartsWith("Profile 管理器调用失败：")) { }
        Assert(loadedField.GetValue(firstReadFailed) is false, "broken initial read opened auto-save gate");
        firstReadFailed.NativeLifeFeedbackEnabled = true;
        firstReadFailed.BestdoriAutoUpdateEnabled = false;
        await Task.Delay(750);
        Assert(await File.ReadAllTextAsync(selectionPath) == "broken first selection",
            "broken initial read auto-saved UI defaults");
        var repairedSelection = "{\"version\":1,\"pinned\":{},\"runtime_options\":{\"native_life_feedback_enabled\":true,\"native_early_start_enabled\":true,\"bestdori_auto_update_interval_hours\":48}}";
        await File.WriteAllTextAsync(selectionPath, repairedSelection);
        var firstRetry = firstReadFailed.EnsureLoadedAsync();
        var sharedRetry = firstReadFailed.EnsureLoadedAsync();
        Assert(ReferenceEquals(firstRetry, sharedRetry), "concurrent category attachments did not share in-flight load");
        try { await Task.WhenAll(firstRetry, sharedRetry); }
        catch (InvalidOperationException) when (firstReadFailed.StatusText.StartsWith("Profile 管理器调用失败：")) { }
        Assert(loadedField.GetValue(firstReadFailed) is true,
            "reattachment after repaired first read reused completed failed load");
        Assert(firstReadFailed.NativeLifeFeedbackEnabled && firstReadFailed.BestdoriAutoUpdateIntervalHours == 48,
            "reattachment did not consume repaired runtime options");
        Assert(await File.ReadAllTextAsync(selectionPath) == repairedSelection,
            "successful reattachment wrote default options back");
        await File.WriteAllTextAsync(selectionPath,
            "{\"version\":1,\"pinned\":{},\"runtime_options\":{\"native_realtime_enabled\":false}}");
        var oldSelection = await File.ReadAllTextAsync(selectionPath);
        var model = new PerformanceProfileSettingsUserControlModel();
        models.Add(model);
        await Task.WhenAll(model.EnsureLoadedAsync(), model.EnsureLoadedAsync());
        Assert(model.CooperativeMemberLoadingGuardEnabled && model.LiveBoostSettingsEnabled, "old selection did not load enabled defaults");
        Assert(model.NativeLifeFeedbackInitialStepMs == 45, "old selection did not default initial step to 45 ms");
        Assert(model.BestdoriAutoUpdateEnabled && model.BestdoriAutoUpdateIntervalHours == 24,
            "old selection did not migrate auto update defaults");
        Assert(await File.ReadAllTextAsync(selectionPath) == oldSelection, "refresh auto-saved defaults");
        model.LiveBoostTarget = 2;
        model.LiveBoostSettingsEnabled = false;
        model.CooperativeMemberLoadingGuardEnabled = false;
        model.NativeLifeFeedbackEnabled = true;
        model.NativeLifeFeedbackInitialStepMs = 37;
        model.NativeWaitJitterFilterEnabled = true;
        model.NativeRandomGreatEnabled = true;
        model.NativeRandomGreatBasePercent = 3.5m;
        model.NativeRandomGreatLevelStart = 25;
        model.NativeRandomGreatPerLevelPercent = .5m;
        model.NativeRandomGreatMaxPercent = 7m;
        model.NativeRandomGreatOffsetMs = 50;
        model.ChartPredictionEnabled = false;
        model.ChartPredictPresses = false;
        // 分类挂载和显式刷新均不得覆盖尚在 debounce 中的运行设置。
        await model.EnsureLoadedAsync();
        await model.RefreshAsync();
        Assert(model.NativeLifeFeedbackEnabled && !model.ChartPredictionEnabled && !model.ChartPredictPresses,
            "category attachment or refresh replaced pending edits");
        model.BestdoriAutoUpdateEnabled = false;
        model.BestdoriAutoUpdateIntervalHours = 72;
        await WaitUntilAsync(() => JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<bool?>("cooperative_member_loading_guard_enabled") == false, TimeSpan.FromSeconds(5));
        var reloaded = new PerformanceProfileSettingsUserControlModel();
        models.Add(reloaded);
        await reloaded.RefreshAsync();
        Assert(!reloaded.CooperativeMemberLoadingGuardEnabled, "saved false did not survive refresh");
        Assert(!reloaded.LiveBoostSettingsEnabled && reloaded.LiveBoostTarget == 2, "disabled live boost settings did not survive real manager roundtrip");
        Assert(!reloaded.NativeRealtimeEnabled, "guard must be independent of native input switch");
        Assert(reloaded.NativeLifeFeedbackEnabled && reloaded.NativeWaitJitterFilterEnabled,
            "experimental Native settings did not persist through real manager");
        Assert(reloaded.NativeLifeFeedbackInitialStepMs == 37, "initial step did not persist through real manager auto-save/reload");
        Assert(reloaded.NativeRandomGreatEnabled && reloaded.NativeRandomGreatBasePercent == 3.5m
            && reloaded.NativeRandomGreatLevelStart == 25 && reloaded.NativeRandomGreatPerLevelPercent == .5m
            && reloaded.NativeRandomGreatMaxPercent == 7m && reloaded.NativeRandomGreatOffsetMs == 50,
            "random GREAT settings did not persist through real manager");
        Assert(!reloaded.ChartPredictionEnabled && !reloaded.ChartPredictPresses,
            "Legacy false choices were lost when saving Native or chart update settings");
        Assert(!reloaded.BestdoriAutoUpdateEnabled && reloaded.BestdoriAutoUpdateIntervalHours == 72,
            "disabled auto update/custom interval did not persist through real manager");
        // 管理器暂时无法读取配置：保存重试耗尽后仍保留编辑，由用户刷新触发有限重试。
        var beforeSaveFailure = await File.ReadAllTextAsync(selectionPath);
        await File.WriteAllTextAsync(selectionPath, "temporarily broken for save");
        reloaded.BestdoriAutoUpdateIntervalHours = 73;
        var saveAction = (DebouncedAsyncAction)autoSaveField.GetValue(reloaded)!;
        var debouncePending = typeof(DebouncedAsyncAction).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await WaitUntilAsync(() => reloaded.StatusText.Contains("自动保存失败")
            && debouncePending.GetValue(saveAction) == null, TimeSpan.FromSeconds(5));
        Assert(type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reloaded) != null,
            "failed save discarded pending edits");
        Assert(await File.ReadAllTextAsync(selectionPath) == "temporarily broken for save",
            "failed save replaced invalid file");
        await File.WriteAllTextAsync(selectionPath, beforeSaveFailure);
        await reloaded.RefreshAsync();
        await WaitUntilAsync(() => JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<int?>("bestdori_auto_update_interval_hours") == 73
            && reloaded.StatusText.StartsWith("共 "), TimeSpan.FromSeconds(5));
        Assert(loadedField.GetValue(reloaded) is true && reloaded.BestdoriAutoUpdateIntervalHours == 73,
            "user refresh did not persist pending edits and reload after service recovery");
        reloaded.SkipResultCheck = true;
        await WaitUntilAsync(() => JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<bool?>("skip_result_check") == true, TimeSpan.FromSeconds(5));
        Assert(JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<bool?>("cooperative_member_loading_guard_enabled") == false, "other option save lost false");
        Assert(JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<bool?>("live_boost_settings_enabled") == false, "other option save lost disabled live boost settings");
        Assert(JObject.Parse(File.ReadAllText(selectionPath))["runtime_options"]?
            .Value<bool?>("native_life_feedback_enabled") == true, "other option save lost experiment");
        await WaitUntilAsync(() => type.GetField("_pendingRuntimeOptions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(reloaded) == null, TimeSpan.FromSeconds(5));
        ((DebouncedAsyncAction)autoSaveField.GetValue(reloaded)!).Cancel();
        await File.WriteAllTextAsync(selectionPath, "broken selection");
        try { await reloaded.RefreshAsync(); }
        catch (InvalidOperationException) when (reloaded.StatusText.StartsWith("Profile 管理器调用失败："))
        {
            // 无 UI 的测试进程可能没有 Toast 服务，读取失败状态仍须关闭保存门禁。
        }
        Assert(loadedField.GetValue(reloaded) is false, "failed refresh must close auto-save gate");
        reloaded.LiveBoostSettingsEnabled = true;
        reloaded.CooperativeMemberLoadingGuardEnabled = true;
        reloaded.BestdoriAutoUpdateEnabled = true;
        reloaded.BestdoriAutoUpdateIntervalHours = 1;
        reloaded.SkipResultCheck = false;
        reloaded.NativeLifeFeedbackEnabled = false;
        reloaded.NativeLifeFeedbackInitialStepMs = 45;
        reloaded.NativeWaitJitterFilterEnabled = false;
        reloaded.NativeRandomGreatEnabled = false;
        reloaded.NativeRandomGreatBasePercent = 2m;
        reloaded.NativeRandomGreatOffsetMs = 45;
        await Task.Delay(750);
        Assert(await File.ReadAllTextAsync(selectionPath) == "broken selection", "failed read overwrote file with defaults");
        Console.WriteLine("Cooperative guard profile-manager persistence tests passed: " + root);
    }
    finally
    {
        foreach (var model in models)
            ((DebouncedAsyncAction)autoSaveField.GetValue(model)!).Cancel();
        if (originalConfig != null) await File.WriteAllBytesAsync(configPath, originalConfig);
        else File.Delete(configPath);
    }
}

static void ProfileCurrentSelectionMarkerIsIndependentFromGridSelection()
{
    var current = new PerformanceProfileItem(new JObject
    {
        ["filename"] = "expert-current.json",
        ["difficulty"] = "Expert",
    }, isCurrentSelection: true);
    var inspected = new PerformanceProfileItem(new JObject
    {
        ["filename"] = "special-inspected.json",
        ["difficulty"] = "Special",
    });

    Assert(current.IsCurrentSelection, "current profile marker was not retained");
    Assert(!inspected.IsCurrentSelection, "ordinary grid selection was marked current");
}

static void ProfileSelectionRequestUsesTaskDifficulty()
{
    var request = PerformanceProfileSettingsUserControlModel.CreateSetCurrentProfileRequest(
        "Easy",
        "expert-current.json");

    Assert(request.Value<string>("operation") == "pin", "profile selection operation changed");
    Assert(request.Value<string>("difficulty") == "Easy", "profile selection used source difficulty");
    Assert(request.Value<string>("profile") == "expert-current.json", "profile selection filename changed");
}

static void CalibrationRecordsReadNestedSessionResults()
{
    static JObject Attempt(int perfect, int great, int good, int bad, int miss) =>
        new()
        {
            ["suggested_timing_offset_ms"] = -12,
            ["result"] = new JObject
            {
                ["song_id"] = "song-306",
                ["perfect"] = perfect,
                ["great"] = great,
                ["good"] = good,
                ["bad"] = bad,
                ["miss"] = miss,
                ["fast"] = 3,
                ["slow"] = 2,
                ["hit_rate"] = 0.9875,
                ["confidence"] = 0.9,
            },
        };

    var item = new PerformanceProfileItem(new JObject
    {
        ["rehearsals"] = new JArray(Attempt(355, 41, 0, 0, 5)),
        ["formal"] = Attempt(370, 25, 0, 0, 6),
    });

    Assert(
        item.CalibrationRecordsText.Contains("355/41/0/0/5"),
        $"nested rehearsal judgements missing: {item.CalibrationRecordsText}");
    Assert(
        item.CalibrationRecordsText.Contains("370/25/0/0/6"),
        $"nested formal judgements missing: {item.CalibrationRecordsText}");
    Assert(
        item.CalibrationRecordsText.Contains("时序建议 -12 ms"),
        $"attempt-level timing suggestion missing: {item.CalibrationRecordsText}");
}

static void ChartCatalogSummaryIsReadable()
{
    var clientType = typeof(PerformanceProfileSettingsUserControlModel).Assembly.GetType(
        "MFAAvalonia.ViewModels.UsersControls.Settings.ProfileManagerClient")
        ?? throw new InvalidOperationException("profile manager client missing");
    var formatter = clientType.GetMethod(
        "FormatChartCatalogStatus",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
        ?? throw new InvalidOperationException("chart catalog formatter missing");
    var text = (string?)formatter.Invoke(null, [new JObject
    {
        ["generated_at"] = "2026-08-30T00:00:00Z",
        ["summary"] = new JObject
        {
            ["songs_with_charts"] = 809,
            ["charts"] = 1777,
            ["jackets"] = 867,
            ["recoverable_errors"] = 2,
            ["fatal_errors"] = 1,
        },
    }]);
    Assert(text != null && text.Contains("809 首 / 1777 张谱面 / 867 个封面 / 3 个错误"),
        $"unexpected chart catalog status: {text}");
}

static void ApplicationBrandingUsesProjectName()
{
    Assert(
        MFAAvalonia.Assets.Localization.Strings.AppTitle == "MaaBanGDream",
        $"unexpected application title: {MFAAvalonia.Assets.Localization.Strings.AppTitle}");
    Assert(
        MFAAvalonia.Helper.IconHelper.DefaultBrandIconUri.EndsWith(
            "/Assets/maabangdream-icon.png",
            StringComparison.Ordinal),
        $"unexpected application icon: {MFAAvalonia.Helper.IconHelper.DefaultBrandIconUri}");
    Assert(IconHelper.DefaultBrandWindowIconUri.EndsWith("/Assets/logo.ico", StringComparison.Ordinal),
        "default Windows window icon must use the multi-size ICO");
    var sourceRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    var originalIcon = File.ReadAllBytes(Path.Combine(sourceRoot, "MFAAvalonia", "Assets", "logo-v2.ico"));
    Assert(originalIcon.SequenceEqual(File.ReadAllBytes(Path.Combine(sourceRoot, "MFAAvalonia", "Assets", "logo.ico"))),
        "full ICO must be reused without re-encoding");
    // 独立加载器通过运行时 URI 验证编译资源，既防旧缓存，也不初始化全局 UI 平台。
    var compiledAssetLoader = new Avalonia.Platform.StandardAssetLoader();
    foreach (var (uri, fileName) in new[] { (IconHelper.DefaultBrandIconUri, "maabangdream-icon.png"), (IconHelper.DefaultBrandWindowIconUri, "logo.ico") })
    {
        using var compiledAsset = compiledAssetLoader.Open(new Uri(uri));
        using var compiledBytes = new MemoryStream();
        compiledAsset.CopyTo(compiledBytes);
        Assert(compiledBytes.ToArray().SequenceEqual(File.ReadAllBytes(Path.Combine(sourceRoot, "MFAAvalonia", "Assets", fileName))),
            "compiled Avalonia asset differs from source: " + uri);
    }
    Console.WriteLine("Compiled branding PNG and ICO match source assets through Avalonia URI loading");
    using var reader = new BinaryReader(new MemoryStream(originalIcon));
    Assert(reader.ReadUInt16() == 0 && reader.ReadUInt16() == 1 && reader.ReadUInt16() == 7,
        "full ICO must retain all seven sizes");
    var sizes = new List<int>();
    for (var index = 0; index < 7; index++)
    {
        var width = reader.ReadByte();
        var height = reader.ReadByte();
        Assert(width == height, "ICO frame must stay square");
        sizes.Add(width == 0 ? 256 : width);
        reader.ReadBytes(6);
        var frameLength = reader.ReadUInt32();
        var frameOffset = reader.ReadUInt32();
        if (width == 64)
            Assert(originalIcon.AsSpan((int)frameOffset, (int)frameLength).SequenceEqual(
                    File.ReadAllBytes(Path.Combine(sourceRoot, "MFAAvalonia", "Assets", "maabangdream-icon.png"))),
                "title and updater bitmap must be the unchanged full 64px ICO frame");
    }
    Assert(sizes.Order().SequenceEqual(new[] { 16, 24, 32, 48, 64, 128, 256 }), "ICO frame sizes changed");
    var view = System.Xml.Linq.XDocument.Load(Path.Combine(sourceRoot, "MFAAvalonia", "Views", "Windows", "RootView.axaml"));
    var image = view.Descendants().Single(node => node.Name.LocalName == "SukiWindow.LogoContent").Elements().Single();
    Assert((string?)image.Attribute("Width") == "32" && (string?)image.Attribute("Height") == "32"
        && (string?)image.Attribute("Stretch") == "Uniform"
        && (string?)image.Attribute("RenderOptions.BitmapInterpolationMode") == "HighQuality",
        "title logo must retain its proportions with high-quality 32px scaling");
    var updater = System.Xml.Linq.XDocument.Load(Path.Combine(sourceRoot, "MFAUpdater", "MFAUpdater.csproj"));
    Assert(updater.Descendants().Single(node => node.Name.LocalName == "ApplicationIcon").Value == "..\\MFAAvalonia\\Assets\\logo.ico",
        "updater executable must share the full application ICO");
    foreach (var (name, path) in new[] { ("logo.ico", "..\\MFAAvalonia\\Assets\\logo.ico"), ("brand.png", "..\\MFAAvalonia\\Assets\\maabangdream-icon.png") })
        Assert(updater.Descendants().Any(node => node.Name.LocalName == "EmbeddedResource"
            && (string?)node.Attribute("Include") == path && (string?)node.Attribute("Link") == name),
            "updater embedded branding must keep its name and full artwork: " + name);
}

static void NativeGitHubUpdaterSelectsPortablePackageSafely()
{
    var assets = new[]
    {
        new VersionChecker.GitHubReleaseAsset("MaaBanGDream-v1.3.6-win-x64-update.zip.sha256", "update-sha", ""),
        new VersionChecker.GitHubReleaseAsset("MaaBanGDream-v1.3.6-win-x64.zip", "full", "full-hash"),
        new VersionChecker.GitHubReleaseAsset("MaaBanGDream-v1.3.6-win-x64.zip.sha256", "full-sha", ""),
        new VersionChecker.GitHubReleaseAsset("MaaBanGDream-v1.3.6-win-x64-update.zip", "update", "update-hash"),
    };
    var runtimeFree = VersionChecker.SelectGitHubReleaseAsset(assets, "win", "win", "x64", true);
    Assert(runtimeFree.Url == "update", $"expected runtime-free update archive, got {runtimeFree.Name}");
    var full = VersionChecker.SelectGitHubReleaseAsset(assets, "win", "win", "x64", false);
    Assert(full.Url == "full", $"expected full archive when runtime is missing, got {full.Name}");
}

static void NativeGitHubUpdaterRejectsAmbiguousArchives()
{
    var assets = new[]
    {
        new VersionChecker.GitHubReleaseAsset("one-win-x64-update.zip", "one", ""),
        new VersionChecker.GitHubReleaseAsset("two-win-x64-update.zip", "two", ""),
    };
    try
    {
        VersionChecker.SelectGitHubReleaseAsset(assets, "win", "win", "x64", true);
        throw new InvalidOperationException("ambiguous archives were accepted");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("不唯一", StringComparison.Ordinal))
    {
    }
}

static void GitHubOnlyResourcesCoerceLegacyMirrorSelection()
{
    Assert(VersionChecker.NormalizeResourceDownloadSourceIndex(1, null) == 0,
        "resource without RID must use GitHub");
    Assert(VersionChecker.NormalizeResourceDownloadSourceIndex(1, "resource-rid") == 1,
        "resource with RID should retain Mirror selection");
}

static async Task<(bool Success, string Path)> InvokeNativeDownloadAsync(string url, string path)
{
    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    return await VersionChecker.DownloadFileWithClientAsync(httpClient, url, path);
}

static async Task<string> ServeDownloadOnceAsync(
    TcpListener listener,
    byte[] payload,
    bool honorRange,
    bool alreadyComplete = false)
{
    using var client = await listener.AcceptTcpClientAsync();
    await using var stream = client.GetStream();
    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
    var headers = new StringBuilder();
    string? line;
    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
        headers.AppendLine(line);
    var headerText = headers.ToString();
    var rangeMatch = System.Text.RegularExpressions.Regex.Match(
        headerText,
        @"Range:\s*bytes=(\d+)-",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    var start = rangeMatch.Success ? int.Parse(rangeMatch.Groups[1].Value) : 0;
    if (alreadyComplete)
    {
        var rangeResponse = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{payload.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(rangeResponse);
        return headerText;
    }
    var responseStart = honorRange ? start : 0;
    var status = honorRange && start > 0 ? "206 Partial Content" : "200 OK";
    var responseHeaders = new StringBuilder()
        .Append($"HTTP/1.1 {status}\r\n")
        .Append($"Content-Length: {payload.Length - responseStart}\r\n");
    if (status.StartsWith("206", StringComparison.Ordinal))
        responseHeaders.Append($"Content-Range: bytes {responseStart}-{payload.Length - 1}/{payload.Length}\r\n");
    responseHeaders.Append("Connection: close\r\n\r\n");
    var headerBytes = Encoding.ASCII.GetBytes(responseHeaders.ToString());
    await stream.WriteAsync(headerBytes);
    await stream.WriteAsync(payload.AsMemory(responseStart));
    return headerText;
}

static async Task NativeDownloaderResumesAndRestartsSafelyAsync()
{
    var payload = Encoding.UTF8.GetBytes("native updater resumable payload");
    foreach (var honorRange in new[] { true, false })
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var tempRoot = Path.Combine(Path.GetTempPath(), $"mfa-download-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            var target = Path.Combine(tempRoot, "payload.zip");
            await File.WriteAllBytesAsync(target + ".part", payload[..7]);
            var serverTask = ServeDownloadOnceAsync(listener, payload, honorRange);
            var result = await InvokeNativeDownloadAsync(
                $"http://127.0.0.1:{port}/payload.zip",
                target).WaitAsync(TimeSpan.FromSeconds(10));
            var requestHeaders = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert(requestHeaders.Contains("Range: bytes=7-", StringComparison.OrdinalIgnoreCase),
                "resume request did not contain the expected Range header");
            Assert(result.Success && File.Exists(target), "native downloader did not finalize the archive");
            Assert((await File.ReadAllBytesAsync(target)).SequenceEqual(payload),
                honorRange ? "206 resume produced incorrect bytes" : "200 restart produced incorrect bytes");
            Directory.Delete(tempRoot, true);
        }
        finally
        {
            listener.Stop();
        }
    }

    var completedListener = new TcpListener(IPAddress.Loopback, 0);
    completedListener.Start();
    try
    {
        var port = ((IPEndPoint)completedListener.LocalEndpoint).Port;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mfa-download-complete-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var target = Path.Combine(tempRoot, "payload.zip");
        await File.WriteAllBytesAsync(target + ".part", payload);
        var serverTask = ServeDownloadOnceAsync(completedListener, payload, true, alreadyComplete: true);
        var result = await InvokeNativeDownloadAsync(
            $"http://127.0.0.1:{port}/payload.zip",
            target).WaitAsync(TimeSpan.FromSeconds(10));
        var requestHeaders = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(requestHeaders.Contains($"Range: bytes={payload.Length}-", StringComparison.OrdinalIgnoreCase),
            "completed partial file did not send the expected Range header");
        Assert(result.Success && (await File.ReadAllBytesAsync(target)).SequenceEqual(payload),
            "416 completion did not finalize the existing partial file");
        Directory.Delete(tempRoot, true);
    }
    finally
    {
        completedListener.Stop();
    }
}

static async Task NativeDownloaderRejectsShaMismatchAsync()
{
    var tempPath = Path.Combine(Path.GetTempPath(), $"mfa-sha-test-{Guid.NewGuid():N}.zip");
    await File.WriteAllBytesAsync(tempPath, Encoding.UTF8.GetBytes("payload"));
    try
    {
        Assert(!await VersionChecker.VerifyFileSha256Async(tempPath, new string('0', 64)),
            "SHA256 mismatch was accepted");
    }
    finally
    {
        File.Delete(tempPath);
    }
}

static async Task AboutMetadataMergeAndLateLoadAsync()
{
    var metadata = new JObject
    {
        ["name"] = "MaaBanGDream",
        ["label"] = "BanG Dream! 自动化（MaaFramework）",
        ["version"] = "1.3.6",
        ["icon"] = "docs/assets/maabangdream-logo-v1.png",
        ["about_icon"] = "docs/assets/maabangdream-about-v1.png",
    }.ToObject<MFAAvalonia.Extensions.MaaFW.MaaInterface>()
      ?? throw new InvalidOperationException("failed to create About metadata");
    Assert(metadata.Icon == "docs/assets/maabangdream-logo-v1.png",
        "top-level interface icon was not retained for the About page");
    Assert(metadata.AboutIcon == "docs/assets/maabangdream-about-v1.png",
        "dedicated About icon was not retained");

    var baseMetadata = new MFAAvalonia.Extensions.MaaFW.MaaInterface
    {
        Icon = "base-icon.png",
        AboutIcon = "base-about.png",
    };
    baseMetadata.Merge(metadata);
    Assert(baseMetadata.Icon == "docs/assets/maabangdream-logo-v1.png",
        "merged interface lost the top-level icon");
    Assert(baseMetadata.AboutIcon == "docs/assets/maabangdream-about-v1.png",
        "merged interface lost the dedicated About icon");

    var tempDirectory = Path.Combine(Path.GetTempPath(), $"mfa-about-{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(Path.Combine(tempDirectory, "docs"));
        await File.WriteAllTextAsync(Path.Combine(tempDirectory, "docs", "about.md"), "项目简介");
        await File.WriteAllTextAsync(Path.Combine(tempDirectory, "docs", "contact.md"), "联系方式");
        await File.WriteAllTextAsync(Path.Combine(tempDirectory, "docs", "license.md"), "许可证");
        metadata.Description = "docs/about.md";
        metadata.Contact = "docs/contact.md";
        metadata.License = "docs/license.md";
        var content = await MFAAvalonia.Extensions.MaaFW.MaaProcessor.ResolveSettingsMetadataContentAsync(
            metadata, tempDirectory);
        Assert(content.description == "项目简介" && content.contact == "联系方式" && content.license == "许可证",
            "late SettingsViewModel metadata refresh did not resolve all interface content");
    }
    finally
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, true);
    }
}

static async Task GitHubReleaseNotesUseExactTagAndWebFallbackAsync()
{
    var tempDirectory = Path.Combine(Path.GetTempPath(), $"mfa-release-{Guid.NewGuid():N}");
    try
    {
        var mismatchHandler = new GitHubRouteHandler(request =>
            GitHubResponse(request, HttpStatusCode.OK, "{\"tag_name\":\"v1.3.6\",\"body\":\"旧版本\"}"));
        using (var mismatchClient = new HttpClient(mismatchHandler))
        {
            try
            {
                await VersionChecker.GetGitHubReleaseNotesAsync(
                    "owner", "repo", "v1.3.7", mismatchClient, mismatchClient, tempDirectory);
                throw new InvalidOperationException("mismatched release tag was accepted");
            }
            catch (InvalidDataException)
            {
            }
        }

        var handler = new GitHubRouteHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/releases/tags/v1.3.6", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.Forbidden, "", reasonPhrase: "rate limit exceeded");
            if (path.EndsWith("/releases/tag/v1.3.6", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.OK,
                    "<div data-test-selector=\"body-content\" class=\"markdown-body\"><p>最新说明</p><div><strong>嵌套正文</strong></div></div>");
            throw new InvalidOperationException($"unexpected release-note request: {request.RequestUri}");
        });
        using var client = new HttpClient(handler);
        var result = await VersionChecker.GetGitHubReleaseNotesAsync(
            "owner", "repo", "v1.3.6", client, client, tempDirectory);
        Assert(!result.FromCache && result.Content.Contains("最新说明") && result.Content.Contains("嵌套正文"),
            "rate-limited release body did not use the same-tag GitHub web page");
        Assert(handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/releases/tag/v1.3.6", StringComparison.Ordinal)),
            "release body fallback queried a page other than the requested tag");

        var cacheHandler = new GitHubRouteHandler(request =>
            GitHubResponse(request, HttpStatusCode.Forbidden, "bad credentials"));
        using var cacheClient = new HttpClient(cacheHandler);
        var cached = await VersionChecker.GetGitHubReleaseNotesAsync(
            "owner", "repo", "v1.3.6", cacheClient, cacheClient, tempDirectory);
        Assert(cached.FromCache && cached.Content.Contains("本地缓存") && cached.Content.Contains("最新说明"),
            "same-version release cache was not clearly identified after a network failure");
        Assert(cacheHandler.Requests.All(uri => !uri.AbsolutePath.EndsWith("/releases/tag/v1.3.6", StringComparison.Ordinal)),
            "ordinary forbidden response must not use the release web fallback");
    }
    finally
    {
        Directory.Delete(tempDirectory, true);
    }
}

static async Task GitHubLatestReleaseNotesIncludeLatestTagAsync()
{
    var tempDirectory = Path.Combine(Path.GetTempPath(), $"mfa-latest-release-{Guid.NewGuid():N}");
    try
    {
        var handler = new GitHubRouteHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/releases/latest", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.Forbidden, "", new Uri("https://github.com/owner/repo/releases/tag/v1.3.8"), reasonPhrase: "rate limit exceeded");
            if (request.RequestUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/releases/latest", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.OK, "", new Uri("https://github.com/owner/repo/releases/tag/v1.3.8"));
            if (path.EndsWith("/releases/tag/v1.3.8", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.OK,
                    "<div data-test-selector=\"body-content\" class=\"markdown-body\"><p>最新版本说明</p></div>");
            throw new InvalidOperationException($"unexpected latest release request: {request.RequestUri}");
        });
        using var client = new HttpClient(handler);
        var latest = await VersionChecker.GetLatestGitHubReleaseNotesAsync(
            "owner", "repo", client, client, tempDirectory);
        Assert(latest.Version == "v1.3.8" && latest.Content.Contains("最新版本说明"),
            "latest release body did not report the redirected latest tag");
        Assert(handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)),
            "latest release lookup did not use the latest endpoint");
        Assert(handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/releases/tag/v1.3.8", StringComparison.Ordinal)),
            "rate-limited latest release did not read the redirected tag body");

        Assert(VersionChecker.CanShowPendingResourceChangelog("v1.3.8", "1.3.8"),
            "GitHub tag and installed interface version were not treated as the same release");
        Assert(!VersionChecker.CanShowPendingResourceChangelog("v1.3.8", "v1.3.7"),
            "failed update would have displayed a mismatched changelog");

        var manifestRoot = Path.Combine(tempDirectory, "install");
        Directory.CreateDirectory(manifestRoot);
        await File.WriteAllTextAsync(Path.Combine(manifestRoot, "update-manifest.json"), "{\"version\":\"1.3.8\"}");
        Assert(VersionChecker.HasInstalledUpdateManifestVersion(manifestRoot, "v1.3.8"),
            "matching update manifest did not prove the portable update completed");
        Assert(!VersionChecker.HasInstalledUpdateManifestVersion(manifestRoot, "v1.3.7"),
            "mismatched update manifest was accepted");
    }
    finally
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, true);
    }
}

static async Task AnnouncementsCacheAndContentChangesAsync()
{
    var root = Path.Combine(AppContext.BaseDirectory, "announcement-test-" + Guid.NewGuid().ToString("N"));
    var url = "https://example.invalid/announcement.md";
    try
    {
        Directory.CreateDirectory(Path.Combine(root, "docs"));
        File.WriteAllText(Path.Combine(root, "docs", "announcement.md"), "# Bundled\n\nOffline notice");
        var offline = await MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ResolveAnnouncementAsync(url, root, () => Task.FromResult(string.Empty));
        Assert(offline.Contains("Offline notice"), "first offline launch lost the bundled announcement");
        var live = await MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ResolveAnnouncementAsync(url, root, () => Task.FromResult("# Online\n\nNew notice"));
        var cached = await MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ResolveAnnouncementAsync(url, root, () => Task.FromException<string>(new IOException("offline")));
        Assert(live == cached, "network failure did not retain the cached notice");
        var other = await MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ResolveAnnouncementAsync("https://other.invalid/notice.md", root, () => Task.FromResult(string.Empty));
        Assert(other == string.Empty, "announcement cache leaked to a different source");
        var one = MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ComputeFingerprint([
            new() { Title = "Notice", Content = "First\r\nSecond" }]);
        var equivalent = MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ComputeFingerprint([
            new() { Title = "Notice", Content = " First\nSecond\n" }]);
        var changed = MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ComputeFingerprint([
            new() { Title = "Notice", Content = "Changed" }]);
        Assert(one == equivalent && one != changed, "announcement fingerprint missed or invented a content change");
        Assert(!MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ShouldShowAnnouncement(false, false, one, one), "unchanged notice repeated");
        Assert(MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ShouldShowAnnouncement(false, true, one, changed), "new notice inherited the previous suppression");
        Assert(MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ShouldShowAnnouncement(true, true, one, one), "manual announcement viewing was suppressed");
        Assert(!MFAAvalonia.ViewModels.Windows.AnnouncementViewModel.ShouldShowAnnouncement(false, true, "", one), "legacy suppression was discarded");
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

static void PackagedReleaseNotesAreReadLocally()
{
    var tempDirectory = Path.Combine(Path.GetTempPath(), $"mfa-packaged-release-{Guid.NewGuid():N}");
    try
    {
        var resourceDirectory = Path.Combine(tempDirectory, "resource");
        Directory.CreateDirectory(resourceDirectory);
        File.WriteAllText(Path.Combine(resourceDirectory, "Release.md"), "# v1.3.7\n\n本地发布说明");

        Assert(VersionChecker.TryReadPackagedReleaseNotes(tempDirectory, out var content)
               && content.Contains("本地发布说明", StringComparison.Ordinal),
            "validated update package release notes were not read locally");

        File.WriteAllText(Path.Combine(resourceDirectory, "Release.md"), "placeholder");
        Assert(!VersionChecker.TryReadPackagedReleaseNotes(tempDirectory, out _),
            "placeholder package release notes were accepted");
    }
    finally
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, true);
    }
}

static HttpResponseMessage GitHubResponse(HttpRequestMessage request, HttpStatusCode status, string body,
    Uri? effectiveUri = null, int? remaining = null, string? reasonPhrase = null)
{
    var response = new HttpResponseMessage(status)
    {
        RequestMessage = new HttpRequestMessage(request.Method, effectiveUri ?? request.RequestUri),
        Content = new StringContent(body, Encoding.UTF8, "text/html"),
    };
    response.ReasonPhrase = reasonPhrase;
    if (remaining.HasValue)
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", remaining.Value.ToString());
    return response;
}

static async Task GitHubRateLimitFallsBackToStableWebReleaseAsync()
{
    var handler = new GitHubRouteHandler(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/releases", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.Forbidden, "", reasonPhrase: "rate limit exceeded");
        if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK, "", new Uri("https://github.com/owner/repo/releases/tag/v1.3.7"));
        if (path.EndsWith("/releases/expanded_assets/v1.3.7", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK,
                "<a href=\"/other/repo/releases/download/v1.3.7/foreign-win-x64-update.zip\">foreign</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.6/stale-win-x64-update.zip\">stale</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64-update.zip\">archive</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64-update.zip.sha256\">update sha</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip\">full</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip.sha256\">full sha</a>");
        if (path.EndsWith(".sha256", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK, new string('a', 64));
        throw new InvalidOperationException($"unexpected GitHub fallback request: {request.RequestUri}");
    });
    using var client = new HttpClient(handler);
    var result = await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync(
        "owner", "repo", true, currentVersion: "v1.3.6", httpClient: client,
        versionTypeOverride: VersionChecker.VersionType.Stable, webFallbackHttpClient: client);

    Assert(result.latestVersion == "v1.3.7", $"unexpected fallback version: {result.latestVersion}");
    Assert(result.url.EndsWith("MaaBanGDream-v1.3.7-win-x64.zip", StringComparison.Ordinal),
        $"unexpected fallback archive: {result.url}");
    Assert(result.sha256 == new string('a', 64), "fallback did not use the exact archive sidecar");
    Assert(handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)),
        "rate-limited GitHub API did not use the stable web-release fallback");
}

static async Task GitHubTagRateLimitFallsBackToExpandedAssetsAsync()
{
    var handler = new GitHubRouteHandler(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/releases", StringComparison.Ordinal))
        {
            if (request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal))
                return GitHubResponse(request, HttpStatusCode.OK, "[]");
            return GitHubResponse(request, HttpStatusCode.OK,
                "[{\"tag_name\":\"v1.3.7\",\"prerelease\":false,\"body\":\"\"}]");
        }
        if (path.EndsWith("/releases/tags/v1.3.7", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.Forbidden, "API rate limit exceeded", remaining: 0);
        if (path.EndsWith("/releases/expanded_assets/v1.3.7", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK,
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64-update.zip\">archive</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64-update.zip.sha256\">update sha</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip\">full</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip.sha256\">full sha</a>");
        if (path.EndsWith(".sha256", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK, new string('b', 64));
        throw new InvalidOperationException($"unexpected GitHub tag fallback request: {request.RequestUri}");
    });
    using var client = new HttpClient(handler);
    var result = await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync(
        "owner", "repo", false, currentVersion: "v1.3.6", httpClient: client,
        versionTypeOverride: VersionChecker.VersionType.Stable, webFallbackHttpClient: client);

    Assert(result.latestVersion == "v1.3.7", "tag fallback changed the selected version");
    Assert(result.sha256 == new string('b', 64), "tag fallback did not validate the exact sidecar");
    Assert(handler.Requests.Any(uri => uri.AbsolutePath.EndsWith("/releases/expanded_assets/v1.3.7", StringComparison.Ordinal)),
        "rate-limited tag API did not use the expanded-assets fallback");
}

static async Task GitHubOrdinaryForbiddenDoesNotFallBackAsync()
{
    var handler = new GitHubRouteHandler(request =>
        GitHubResponse(request, HttpStatusCode.Forbidden, "bad credentials"));
    using var client = new HttpClient(handler);
    try
    {
        await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync(
            "owner", "repo", true, httpClient: client,
            versionTypeOverride: VersionChecker.VersionType.Stable, webFallbackHttpClient: client);
        throw new InvalidOperationException("ordinary forbidden response was accepted");
    }
    catch (Exception ex) when (ex.Message.Contains("403", StringComparison.Ordinal))
    {
    }
    Assert(handler.Requests.All(uri => !uri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)),
        "ordinary forbidden response must not use the public web fallback");
}

static async Task GitHubNonStableChannelsDoNotFallBackAsync()
{
    foreach (var channel in new[] { VersionChecker.VersionType.Beta, VersionChecker.VersionType.Alpha })
    {
        var handler = new GitHubRouteHandler(request =>
            GitHubResponse(request, HttpStatusCode.Forbidden, "rate limit exceeded", remaining: 0));
        using var client = new HttpClient(handler);
        try
        {
            await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync(
                "owner", "repo", true, httpClient: client, versionTypeOverride: channel,
                webFallbackHttpClient: client);
            throw new InvalidOperationException($"{channel} channel unexpectedly used a stable fallback");
        }
        catch (Exception ex) when (ex.Message.Contains("403", StringComparison.Ordinal))
        {
        }
        Assert(handler.Requests.All(uri => !uri.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal)),
            $"{channel} channel must not use the stable web fallback");
    }
}

static async Task GitHubWebFallbackRequiresExactShaSidecarAsync()
{
    var handler = new GitHubRouteHandler(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/releases", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.TooManyRequests, "rate limit exceeded");
        if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK, "", new Uri("https://github.com/owner/repo/releases/tag/v1.3.7"));
        if (path.EndsWith("/releases/expanded_assets/v1.3.7", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK,
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip\">archive</a>" +
                "<a href=\"/owner/repo/releases/download/v1.3.7/MaaBanGDream-v1.3.7-win-x64.zip.sha256\">invalid sidecar</a>");
        if (path.EndsWith(".sha256", StringComparison.Ordinal))
            return GitHubResponse(request, HttpStatusCode.OK, "not a sha256 checksum");
        throw new InvalidOperationException($"unexpected sidecar request: {request.RequestUri}");
    });
    using var client = new HttpClient(handler);
    try
    {
        await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync(
            "owner", "repo", true, httpClient: client,
            versionTypeOverride: VersionChecker.VersionType.Stable, webFallbackHttpClient: client);
        throw new InvalidOperationException("429 fallback accepted a non-matching sidecar");
    }
    catch (Exception ex) when (ex.Message.Contains("SHA256", StringComparison.Ordinal))
    {
    }
}

if (args.Contains("--instance-configuration"))
{
    await InstanceConfigurationTests.RunAsync();
    return;
}

if (args.Contains("--high-resolution"))
{
    HighResolutionOptionRoundtripsAndHonoursAutoSaveBoundary();
    Console.WriteLine("High resolution settings tests passed (defaults, load, capture, auto-save, validation, environment display)");
    return;
}

if (args.Contains("--development-update-child"))
{
    await DevelopmentUpdateTests.ChildAsync(args.Last());
    return;
}

if (args.Contains("--development-update"))
{
    await DevelopmentUpdateTests.RunAsync();
    return;
}

if (args.Contains("--performance-log-retention"))
{
    await PerformanceLogRetentionTests.RunAsync();
    return;
}

if (args.Contains("--score-forecast-child"))
{
    await ScoreForecastTests.ChildAsync(args.Last());
    return;
}

if (args.Contains("--score-forecast"))
{
    await ScoreForecastTests.RunAsync();
    return;
}

if (args.Contains("--framework-logging-child"))
{
    MaaFrameworkLoggingTests.WriteChildReport(args);
    return;
}

if (args.Contains("--framework-logging"))
{
    await MaaFrameworkLoggingTests.RunAsync();
    return;
}

if (args.Contains("--live-stop-confirmation"))
{
    AppBuilder.Configure<Application>().UseWin32().UseSkia().SetupWithoutStarting();
    await LiveStopConfirmationTests.RunAsync();
    Console.WriteLine("Live stop confirmation tests passed (protocol, lifecycle, command races, default/cancel buttons)");
    return;
}

if (args.Contains("--stamina-session-child"))
{
    StaminaSessionTests.WriteChildReport();
    return;
}

if (args.Contains("--stamina-session"))
{
    await StaminaSessionTests.RunAsync();
    Console.WriteLine("Stamina MFA process session tests passed (direct startup, inherited values, real child environments, process isolation)");
    return;
}

if (args.Contains("--power-lifecycle"))
{
    if (!OperatingSystem.IsWindows())
    {
        Console.WriteLine("Power lifecycle tests skipped: Windows native power requests required");
        return;
    }
    // 使用真实 UI 线程约束；无平台的 Dispatcher 会掩盖跨线程释放错误。
    AppBuilder.Configure<Application>().UseWin32().UseSkia().SetupWithoutStarting();
    AppPaths.Initialize();
    var originalWorkingDirectory = Environment.CurrentDirectory;
    try
    {
        // MaaFramework 按工作目录生成调试配置，限定在被忽略的测试输出目录。
        Environment.CurrentDirectory = AppPaths.TempDirectory;
        PreventSleepTracksTasksAndReleasesNativeState();
    }
    finally
    {
        Environment.CurrentDirectory = originalWorkingDirectory;
    }
    Console.WriteLine("Windows task-scoped power lifecycle tests passed (including real task queue and native flags)");
    return;
}

await InstanceConfigurationTests.RunAsync();
await MaaFrameworkLoggingTests.RunAsync();
await DevelopmentUpdateTests.RunAsync();
AdbEndpointGuardDefaultsToEnabledAndHonoursExplicitDisable();
await ScoreForecastTests.RunAsync();
await AdbRouteReconnectTests.RunAsync();
AdbEndpointGuardRejectsDeclaredLdWithInvalidProcessIdentity();
AdbEndpointGuardKeepsSnapshotAndRetryBoundToTheMainRoute();
AdbEndpointGuardKeepsLdInputOnSelectedProcess();
AdbEndpointGuardReadsWindowsPortOwner();
await CatalogMaintenanceTests.RunAsync();
await PerformanceLogRetentionTests.RunAsync();
await DebouncesToLatestChangeAsync();
await SerializesChangesArrivingDuringSaveAsync();
await RetriesOnceAsync();
await ReportsTerminalFailureAfterRetryAsync();
await CancelPreventsPendingSaveAsync();
await RefreshRetryDoesNotDuplicatePendingSaveAsync();
RuntimeOptionsExcludeRemovedProcessCleanupSwitch();
HighResolutionOptionRoundtripsAndHonoursAutoSaveBoundary();
LiveBoostTargetPreservesDefaultsZeroAndAutoSaveBoundary();
NativeExperimentalOptionsKeepBooleanAndSaveBoundaries();
NativeFeedbackInitialStepValidatesAndAutoSaves();
RandomGreatOptionsRoundtripValidateAndPreserveAutoSaveBoundary();
CooperativeLoadingGuardIsVisibleAndPreservesAutoSaveBoundary();
await ProfileManagerPipeUsesUtf8IndependentlyOfConsoleAsync();
await CooperativeLoadingGuardPersistsThroughProfileManagerAsync();
ProfileCurrentSelectionMarkerIsIndependentFromGridSelection();
ProfileSelectionRequestUsesTaskDifficulty();
CalibrationRecordsReadNestedSessionResults();
ChartCatalogSummaryIsReadable();
ApplicationBrandingUsesProjectName();
await AboutMetadataMergeAndLateLoadAsync();
NativeGitHubUpdaterSelectsPortablePackageSafely();
NativeGitHubUpdaterRejectsAmbiguousArchives();
GitHubOnlyResourcesCoerceLegacyMirrorSelection();
await NativeDownloaderResumesAndRestartsSafelyAsync();
await NativeDownloaderRejectsShaMismatchAsync();
await GitHubRateLimitFallsBackToStableWebReleaseAsync();
await GitHubTagRateLimitFallsBackToExpandedAssetsAsync();
await GitHubOrdinaryForbiddenDoesNotFallBackAsync();
await GitHubNonStableChannelsDoNotFallBackAsync();
await GitHubWebFallbackRequiresExactShaSidecarAsync();
await GitHubReleaseNotesUseExactTagAndWebFallbackAsync();
await GitHubLatestReleaseNotesIncludeLatestTagAsync();
PackagedReleaseNotesAreReadLocally();
await AnnouncementsCacheAndContentChangesAsync();
await CatalogMaintenanceTests.GlobalShutdownAsync();
Console.WriteLine("MFA auto-save tests passed (including About metadata and native GitHub updater coverage)");

sealed class GitHubRouteHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request.RequestUri ?? new Uri("https://invalid.local/"));
        return Task.FromResult(responder(request));
    }
}

static class NativePowerTest
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    public static extern uint SetThreadExecutionState(uint flags);
}
