using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

static class InstanceConfigurationTests
{
    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static object? Invoke(object? target, string name, params object[] args) =>
        typeof(MaaProcessorManager).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)!
            .Invoke(target, args);

    private static MaaProcessorManager MigrationManager()
    {
        // 只运行配置迁移，跳过会创建 ViewModel 和设备相关对象的正常构造函数。
        var manager = (MaaProcessorManager)RuntimeHelpers.GetUninitializedObject(typeof(MaaProcessorManager));
        foreach (var name in new[] { "_instances", "_instanceNames", "_instanceOrder", "_lock" })
        {
            var field = typeof(MaaProcessorManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            field.SetValue(manager, Activator.CreateInstance(field.FieldType));
        }
        return manager;
    }

    private static string InstancePath(string id) => Path.Combine(AppPaths.InstancesDirectory, id + ".json");
    private static readonly JArray Tasks = new(new JObject { ["name"] = "原有中文任务", ["enabled"] = true });
    private static Dictionary<string, object> Data(string name = "中文配置") => new()
    {
        [ConfigurationKeys.InstanceName] = name,
        [ConfigurationKeys.TaskItems] = Tasks.DeepClone(),
        ["未知扩展字段"] = "保留中文与特殊字符 🎵"
    };

    public static async Task RunAsync()
    {
        // 测试路径限于当前测试程序的构建输出目录，完全不接触安装目录的用户配置。
        AppPaths.Initialize();
        var oldCurrent = ConfigurationManager.Current;
        var oldName = ConfigurationManager.ConfigName;
        var oldConfigs = ConfigurationManager.Configs.ToArray();
        var oldGlobalError = GlobalConfiguration.HasFileAccessError;
        var oldGlobalMessage = GlobalConfiguration.LastFileAccessErrorMessage;
        var pathField = typeof(AppPaths).GetField("_configDirectory", BindingFlags.Static | BindingFlags.NonPublic)!;
        var oldPath = pathField.GetValue(null);
        var root = Path.Combine(AppContext.BaseDirectory, "atomic-config-tests", Guid.NewGuid().ToString("N"));
        var configDir = Path.Combine(root, "config");
        Directory.CreateDirectory(Path.Combine(configDir, "instances"));
        pathField.SetValue(null, configDir);
        try
        {
            ConfigurationManager.Current = new MFAConfiguration("Default", "config", new());
            ConfigurationManager.ConfigName = "Default";
            ConfigurationManager.Configs.Clear();
            ConfigurationManager.Configs.Add(ConfigurationManager.Current);
            File.WriteAllText(Path.Combine(configDir, "config.json"), "{}");
            CheckUiRetry(root);
            await CheckInstanceSavesAsync();
            await CheckLatestRequestAndUiRetryAsync(root);
            CheckReadFailureProtection();
            await CheckLockedSaveAsync();
            CheckScopedAndPlainMigrations(configDir);
            CheckActiveMigration(configDir);
            CheckRemainingMigration(configDir);
            CheckBootstrapAndScan();
            await CheckGlobalConfigAsync();
            Console.WriteLine("Instance configuration tests passed (atomic writes, 48 concurrent changes, latest request, UI retry, transient/persistent locks, read protection, four migration paths and retries, byte-preserving archives, startup defaults, bootstrap preservation)");
        }
        finally
        {
            pathField.SetValue(null, oldPath);
            ConfigurationManager.Current = oldCurrent;
            ConfigurationManager.ConfigName = oldName;
            typeof(GlobalConfiguration).GetProperty(nameof(GlobalConfiguration.HasFileAccessError))!.SetValue(null, oldGlobalError);
            typeof(GlobalConfiguration).GetProperty(nameof(GlobalConfiguration.LastFileAccessErrorMessage))!.SetValue(null, oldGlobalMessage);
            ConfigurationManager.Configs.Clear();
            foreach (var item in oldConfigs) ConfigurationManager.Configs.Add(item);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckInstanceSavesAsync()
    {
        var missing = new InstanceConfiguration("不存在的中文实例");
        Assert(!File.Exists(missing.GetConfigFilePath()) && !missing.HasLocalConfigData(), "missing instance created a startup file");
        const string id = "任意中文实例";
        var initial = Data();
        initial[ConfigurationKeys.ContinueRunningWhenError] = true;
        initial[ConfigurationKeys.AdbControlInputType] = "Adb";
        JsonHelper.TrySaveJson(InstancePath(id), initial);
        var original = File.ReadAllText(InstancePath(id));
        var instance = new InstanceConfiguration(id);
        Assert(File.ReadAllText(InstancePath(id)) == original, "startup defaults caused a standalone write");
        Assert(!instance.GetValue(ConfigurationKeys.ContinueRunningWhenError, true)
            && instance.GetValue(ConfigurationKeys.AdbControlInputType, "") == "MinitouchAndAdbKey", "startup memory defaults missing");
        await Task.WhenAll(Enumerable.Range(0, 48).Select(index => Task.Run(() => instance.SetValue($"并发键{index}", index))));
        instance.SetValue("最终值", "最新");
        var beforeExplicitChange = JObject.Parse(File.ReadAllText(InstancePath(id)));
        Assert((bool?)beforeExplicitChange[ConfigurationKeys.ContinueRunningWhenError] == true
            && (string?)beforeExplicitChange[ConfigurationKeys.AdbControlInputType] == "Adb"
            && !instance.GetValue(ConfigurationKeys.ContinueRunningWhenError, true)
            && instance.GetValue(ConfigurationKeys.AdbControlInputType, "") == "MinitouchAndAdbKey",
            "unrelated auto-save persisted runtime startup overrides");
        instance.SetValue(ConfigurationKeys.ContinueRunningWhenError, true);
        instance.SetValue(ConfigurationKeys.AdbControlInputType, "Adb");
        var saved = JObject.Parse(File.ReadAllText(InstancePath(id)));
        Assert(Enumerable.Range(0, 48).All(index => (int?)saved[$"并发键{index}"] == index), "concurrent change lost");
        Assert((string?)saved["最终值"] == "最新" && JToken.DeepEquals(saved[ConfigurationKeys.TaskItems], Tasks)
            && saved["未知扩展字段"] != null, "tasks or extension data changed");
        Assert((bool?)saved[ConfigurationKeys.ContinueRunningWhenError] == true
            && (string?)saved[ConfigurationKeys.AdbControlInputType] == "Adb", "UI adjustment was forced back during normal save");
    }

    private static async Task CheckLatestRequestAndUiRetryAsync(string root)
    {
        var path = Path.Combine(root, "请求排序.json");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var delayed = new DelayedValue(entered, release);
        var first = Task.Run(() => JsonHelper.TrySaveJson(path, delayed));
        Assert(entered.Wait(TimeSpan.FromSeconds(5)), "first serializer did not start");
        Assert(JsonHelper.TrySaveJson(path, new { Value = "最新" }), "newer save failed while older serializer was delayed");
        release.Set();
        Assert(!await first && (string?)JObject.Parse(File.ReadAllText(path))["Value"] == "最新", "old snapshot overwrote latest save");

    }

    private static void CheckUiRetry(string root)
    {
        var path = Path.Combine(root, "UI请求排序.json");
        // 同一路径序列化访问 UI 时只排队，不得持有 I/O 锁等待 UI。
        _ = Dispatcher.UIThread;
        Task.Run(() => JsonHelper.SaveJson(path, new InvalidThreadValue())).GetAwaiter().GetResult();
        Assert(JsonHelper.TrySaveJson(path, new { Value = "UI 后续最新" }), "UI save deadlocked or failed");
        Dispatcher.UIThread.RunJobs();
        Assert((string?)JObject.Parse(File.ReadAllText(path))["Value"] == "UI 后续最新", "queued old UI retry overwrote latest save");
        const string id = "删除后不重建";
        JsonHelper.TrySaveJson(InstancePath(id), Data());
        var instance = new InstanceConfiguration(id);
        Task.Run(() => instance.SetValue("待重试", new InvalidThreadValue())).GetAwaiter().GetResult();
        instance.DeleteConfigFile();
        Dispatcher.UIThread.RunJobs();
        Assert(!File.Exists(InstancePath(id)), "queued UI retry recreated a deleted instance");
    }

    private static void CheckReadFailureProtection()
    {
        foreach (var content in new[] { "", "null", "{损坏", "[]", "{\"InstanceName\":3}", "{\"TaskItems\":{}}", "{\"CurrentTasks\":3}" })
        {
            var id = "损坏" + Guid.NewGuid().ToString("N");
            File.WriteAllText(InstancePath(id), content);
            var instance = new InstanceConfiguration(id);
            instance.GetValue(ConfigurationKeys.TaskItems, new List<object>());
            instance.SetValue(ConfigurationKeys.InstanceName, "不应覆盖");
            instance.SetValues(new() { ["默认值"] = 1 });
            instance.RemoveValue("旧值");
            instance.CopyToNewInstance(id + "copy");
            instance.DeleteConfigFile();
            Assert(File.Exists(InstancePath(id)) && File.ReadAllText(InstancePath(id)) == content
                && !File.Exists(InstancePath(id + "copy")), "invalid file overwritten, copied or deleted");
        }
        const string lockedId = "读取暂时失败";
        JsonHelper.TrySaveJson(InstancePath(lockedId), Data());
        InstanceConfiguration locked;
        using (new FileStream(InstancePath(lockedId), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked = new InstanceConfiguration(lockedId);
        var original = File.ReadAllText(InstancePath(lockedId));
        locked.SetValue(ConfigurationKeys.TaskItems, new List<object>());
        Assert(File.ReadAllText(InstancePath(lockedId)) == original, "failed read followed by default save overwrote tasks");
        locked.ReloadFromDisk();
        locked.SetValue("恢复后保存", true);
        var restored = JObject.Parse(File.ReadAllText(InstancePath(lockedId)));
        Assert(JToken.DeepEquals(restored[ConfigurationKeys.TaskItems], Tasks) && (bool?)restored["恢复后保存"] == true,
            "successful explicit reload did not recover writes with original tasks");
    }

    private static async Task CheckLockedSaveAsync()
    {
        const string id = "共享冲突";
        JsonHelper.TrySaveJson(InstancePath(id), Data());
        var instance = new InstanceConfiguration(id);
        using (var blocker = new FileStream(InstancePath(id), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var save = Task.Run(() => instance.SetValue("短暂共享", "成功"));
            await Task.Delay(70);
            blocker.Dispose();
            await save.WaitAsync(TimeSpan.FromSeconds(5));
        }
        var before = File.ReadAllText(InstancePath(id));
        using (new FileStream(InstancePath(id), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var clock = Stopwatch.StartNew();
            instance.SetValue("持续共享", "稍后重试");
            Assert(clock.Elapsed < TimeSpan.FromSeconds(3), "persistent sharing conflict was not bounded");
            Assert(File.ReadAllText(InstancePath(id)) == before, "failed save truncated original file");
        }
        instance.SetValue("最终重试", true);
        var saved = JObject.Parse(File.ReadAllText(InstancePath(id)));
        Assert((string?)saved["短暂共享"] == "成功" && (string?)saved["持续共享"] == "稍后重试"
            && JToken.DeepEquals(saved[ConfigurationKeys.TaskItems], Tasks), "retry lost latest in-memory values or tasks");
        Assert(!Directory.EnumerateFiles(AppPaths.InstancesDirectory, "*.tmp").Any(), "failed save left temporary files");
    }

    private static void SetGlobalSource(string configDir, Dictionary<string, object> data)
    {
        ConfigurationManager.Current = new MFAConfiguration("Default", "config", data);
        ConfigurationManager.ConfigName = "Default";
        Assert(JsonHelper.TrySaveJson(Path.Combine(configDir, "config.json"), data), "source setup failed");
    }

    private static void CheckScopedAndPlainMigrations(string configDir)
    {
        var manager = MigrationManager();
        var source = new Dictionary<string, object> { [ConfigurationKeys.TaskItems] = Tasks.DeepClone(), ["全局值"] = "保留" };
        SetGlobalSource(configDir, source);
        JsonHelper.TrySaveJson(InstancePath("default"), new Dictionary<string, object>());
        using (new FileStream(InstancePath("default"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Invoke(manager, "MigratePlainKeysToDefaultInstance", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(ConfigurationKeys.TaskItems)
            && JObject.Parse(File.ReadAllText(Path.Combine(configDir, "config.json")))[ConfigurationKeys.TaskItems] != null,
            "plain migration removed source after target write failure");
        Invoke(manager, "MigratePlainKeysToDefaultInstance", AppPaths.InstancesDirectory);
        Assert(!ConfigurationManager.Current.Config.ContainsKey(ConfigurationKeys.TaskItems)
            && JToken.DeepEquals(JObject.Parse(File.ReadAllText(InstancePath("default")))[ConfigurationKeys.TaskItems], Tasks),
            "plain migration retry did not complete");

        // 目标提交后清源失败，同值数据仍须在下一次迁移中继续清理。
        File.WriteAllText(InstancePath("default"), "{}");
        SetGlobalSource(configDir, new() { [ConfigurationKeys.TaskItems] = Tasks.DeepClone() });
        using (new FileStream(Path.Combine(configDir, "config.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Invoke(manager, "MigratePlainKeysToDefaultInstance", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(ConfigurationKeys.TaskItems), "source cleanup failure was not retained in memory");
        Invoke(manager, "MigratePlainKeysToDefaultInstance", AppPaths.InstancesDirectory);
        Assert(!ConfigurationManager.Current.Config.ContainsKey(ConfigurationKeys.TaskItems), "same-value plain migration did not retry source cleanup");
        SetGlobalSource(configDir, new() { [ConfigurationKeys.TaskItems] = new JArray("不同旧值") });
        Invoke(manager, "MigratePlainKeysToDefaultInstance", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(ConfigurationKeys.TaskItems), "conflicting plain source was deleted");

        var failedKey = "Instance.锁定实例.TaskItems";
        var successKey = "Instance.正常实例.TaskItems";
        SetGlobalSource(configDir, new() { [failedKey] = Tasks.DeepClone(), [successKey] = Tasks.DeepClone() });
        JsonHelper.TrySaveJson(InstancePath("锁定实例"), Data());
        using (new FileStream(InstancePath("锁定实例"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Invoke(manager, "MigrateScopedKeysToFiles", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(failedKey) && !ConfigurationManager.Current.Config.ContainsKey(successKey),
            "scoped migration did not clean only successful target keys");
        Invoke(manager, "MigrateScopedKeysToFiles", AppPaths.InstancesDirectory);
        Assert(!ConfigurationManager.Current.Config.ContainsKey(failedKey), "scoped migration failed retry");

        SetGlobalSource(configDir, new() { [successKey] = new JArray("不同旧值") });
        Invoke(manager, "MigrateScopedKeysToFiles", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(successKey), "conflicting scoped source was deleted");

        const string corruptId = "迁移目标损坏";
        File.WriteAllText(InstancePath(corruptId), "null");
        var corruptKey = $"Instance.{corruptId}.TaskItems";
        SetGlobalSource(configDir, new() { [corruptKey] = Tasks.DeepClone() });
        Invoke(manager, "MigrateScopedKeysToFiles", AppPaths.InstancesDirectory);
        Assert(ConfigurationManager.Current.Config.ContainsKey(corruptKey) && File.ReadAllText(InstancePath(corruptId)) == "null",
            "corrupt migration target was overwritten");
        File.WriteAllText(InstancePath(corruptId), "{}");
        Invoke(manager, "MigrateScopedKeysToFiles", AppPaths.InstancesDirectory);
        Assert(!ConfigurationManager.Current.Config.ContainsKey(corruptKey), "repaired migration target could not retry");
    }

    private static void CheckActiveMigration(string configDir)
    {
        var manager = MigrationManager();
        var activePath = Path.Combine(configDir, "mfa_活跃中文.json");
        var targetPath = Path.Combine(configDir, "config.json");
        JsonHelper.TrySaveJson(activePath, Data("活跃中文"));
        File.AppendAllText(activePath, " \r\n");
        var originalBytes = File.ReadAllBytes(activePath);
        var oldArchivePath = activePath + ".bak";
        File.WriteAllText(oldArchivePath, "旧归档不得覆盖");
        File.WriteAllText(targetPath, "{}");
        var target = new MFAConfiguration("Default", "config", new());
        var active = new MFAConfiguration("活跃中文", "mfa_活跃中文", Data("活跃中文"));
        ConfigurationManager.Configs.Clear();
        ConfigurationManager.Configs.Add(target);
        ConfigurationManager.Configs.Add(active);
        ConfigurationManager.Current = active;
        ConfigurationManager.ConfigName = active.Name;
        using (new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert((bool)Invoke(manager, "MigrateActiveConfig", configDir)! == false, "active migration falsely reported write success");
        Assert(File.Exists(activePath) && ConfigurationManager.Current == active && ConfigurationManager.Configs.Contains(active),
            "failed active migration removed source or switched config");
        using (new FileStream(activePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert(!(bool)Invoke(manager, "MigrateActiveConfig", configDir)!, "active archive failure falsely reported success");
        Assert(File.ReadAllBytes(activePath).SequenceEqual(originalBytes) && ConfigurationManager.Current == active,
            "failed active archive changed or retired source");
        Assert((bool)Invoke(manager, "MigrateActiveConfig", configDir)! && !File.Exists(activePath)
            && ConfigurationManager.Current == target && !ConfigurationManager.Configs.Contains(active), "active migration retry failed");
        var archives = Directory.EnumerateFiles(configDir, "mfa_活跃中文.json*.bak").ToArray();
        Assert(archives.Length == 2 && File.ReadAllText(oldArchivePath) == "旧归档不得覆盖"
            && archives.Where(path => path != oldArchivePath).Single() is var archive
            && File.ReadAllBytes(archive).SequenceEqual(originalBytes), "active archive bytes changed or old archive overwritten");
        Assert((bool)Invoke(manager, "MigrateActiveConfig", configDir)!
            && Directory.EnumerateFiles(configDir, "mfa_活跃中文.json*.bak").Count() == 2,
            "active archived source was migrated again on restart");
    }

    private static void CheckRemainingMigration(string configDir)
    {
        var manager = MigrationManager();
        var sourcePath = Path.Combine(configDir, "mfa_保留中文.json");
        var originalData = Data("保留中文");
        originalData["Instance.另一个旧实例.AdbControlInputType"] = "旧实例连接类型";
        JsonHelper.TrySaveJson(sourcePath, originalData);
        File.AppendAllText(sourcePath, " \r\n");
        var originalBytes = File.ReadAllBytes(sourcePath);
        var oldArchivePath = sourcePath + ".bak";
        File.WriteAllText(oldArchivePath, "旧归档不得覆盖");
        var targetDirectory = Path.Combine(configDir, "故障目标");
        File.WriteAllText(targetDirectory, "目录暂不可用");
        Invoke(manager, "MigrateRemainingConfigs", configDir, targetDirectory);
        Assert(File.Exists(sourcePath), "remaining migration deleted source after failed target save");
        File.Delete(targetDirectory);
        Directory.CreateDirectory(targetDirectory);
        using (new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Invoke(manager, "MigrateRemainingConfigs", configDir, targetDirectory);
        Assert(File.ReadAllBytes(sourcePath).SequenceEqual(originalBytes)
            && File.ReadAllText(oldArchivePath) == "旧归档不得覆盖", "failed remaining archive changed or retired source");
        Invoke(manager, "MigrateRemainingConfigs", configDir, targetDirectory);
        Assert(!File.Exists(sourcePath) && Directory.EnumerateFiles(targetDirectory, "*.json").Count() == 2,
            "remaining migration archive retry failed to preserve the already committed target");
        foreach (var targetPath in Directory.EnumerateFiles(targetDirectory, "*.json"))
            Assert(JToken.DeepEquals(JObject.Parse(File.ReadAllText(targetPath))[ConfigurationKeys.TaskItems], Tasks),
                "remaining migration lost tasks");
        var archives = Directory.EnumerateFiles(configDir, "mfa_保留中文.json*.bak").ToArray();
        Assert(archives.Length == 2 && File.ReadAllText(oldArchivePath) == "旧归档不得覆盖"
            && File.ReadAllBytes(archives.Single(path => path != oldArchivePath)).SequenceEqual(originalBytes),
            "remaining archive lost original bytes, unknown fields or old instance data");
        Invoke(manager, "MigrateRemainingConfigs", configDir, targetDirectory);
        Assert(Directory.EnumerateFiles(targetDirectory, "*.json").Count() == 2
            && Directory.EnumerateFiles(configDir, "mfa_保留中文.json*.bak").Count() == 2,
            "archived legacy config was scanned and migrated again on restart");

        File.WriteAllText(sourcePath, "null");
        Invoke(manager, "MigrateRemainingConfigs", configDir, targetDirectory);
        Assert(File.ReadAllText(sourcePath) == "null", "unreadable legacy source was deleted");
    }

    private static void CheckBootstrapAndScan()
    {
        JsonHelper.TrySaveJson(InstancePath("default"), new Dictionary<string, object> { [ConfigurationKeys.AdbControlInputType] = "Adb" });
        Assert(!(bool)Invoke(null, "IsBootstrapDefaultInstance", "default")!, "settings-only default was treated as disposable bootstrap");
        File.WriteAllText(InstancePath("default"), "{\"InstanceName\":\"\",\"TaskItems\":[]}");
        Assert((bool)Invoke(null, "IsBootstrapDefaultInstance", "default")!, "known empty bootstrap no longer recognized");
        File.WriteAllText(InstancePath("default"), "null");
        var ids = (List<string>)Invoke(null, "ScanAllInstanceFiles")!;
        Assert(ids.Contains("default"), "damaged default disappeared from startup scan and could be recreated");
    }

    private static async Task CheckGlobalConfigAsync()
    {
        var path = AppPaths.GlobalConfigPath;
        foreach (var text in new[] { "", "null", "{损坏" })
        {
            File.WriteAllText(path, text);
            GlobalConfiguration.SetValue("新增值", "不应覆盖");
            Assert(File.ReadAllText(path) == text, "global config failed read was overwritten");
        }
        File.WriteAllText(path, "{\"保留字段\":\"中文\"}");
        using (var blocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var saving = Task.Run(() => GlobalConfiguration.SetValue("短暂锁", "成功"));
            await Task.Delay(70);
            blocker.Dispose();
            await saving;
        }
        var before = File.ReadAllText(path);
        Assert((string?)JObject.Parse(before)["保留字段"] == "中文" && (string?)JObject.Parse(before)["短暂锁"] == "成功",
            "global atomic save lost fields after transient lock");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            GlobalConfiguration.SetValue("持续锁", "失败保留");
        Assert(File.ReadAllText(path) == before, "global persistent lock changed original config");
    }

    private sealed class DelayedValue(ManualResetEventSlim entered, ManualResetEventSlim release)
    {
        public string Value
        {
            get
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("serializer not released");
                return "旧快照";
            }
        }
    }

    private sealed class InvalidThreadValue
    {
        public string Value => throw new InvalidOperationException("Call from invalid thread");
    }
}
