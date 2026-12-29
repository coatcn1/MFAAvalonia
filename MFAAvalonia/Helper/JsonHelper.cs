using Avalonia.Threading;
using MFAAvalonia.Extensions;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;

namespace MFAAvalonia.Helper;

public static class JsonHelper
{
    // 加载JSON配置（自动处理线程问题，Newtonsoft.Json 反序列化到实体类时会自动忽略注释）
    public static T LoadJson<T>(string filePath, T defaultValue = default, params JsonConverter[] converters)
    {
        return LoadJson(filePath, defaultValue, null, converters);
    }

    public static T LoadJson<T>(string filePath, T defaultValue = default, Action? errorHandle = null, params JsonConverter[] converters)
    {
        try
        {
            EnsureDirectory(filePath);
            if (!File.Exists(filePath)) return defaultValue;

            var json = File.ReadAllText(filePath);
            // Newtonsoft.Json 反序列化到实体类时会自动忽略注释，支持 JSONC 格式
            return TryDeserialize<T>(json, converters) ?? defaultValue;
        }
        catch (Exception ex) when (IsThreadAccessException(ex))
        {
            // 线程错误：切换到UI线程重试
            return DispatcherHelper.RunOnMainThread(() => LoadJson(filePath, defaultValue, errorHandle, converters));
        }
        catch (Exception ex)
        {
            errorHandle?.Invoke();
            LoggerHelper.Error($"配置加载失败：{Path.GetFileName(filePath)}", ex);
            return defaultValue;
        }
    }

    public enum JsonLoadStatus { Missing, Success, Failed }

    private sealed class FileState
    {
        public readonly object Gate = new();
        public long LatestSave;
        public bool WriteBlocked;
    }

    private static readonly ConcurrentDictionary<string, FileState> FileStates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static FileState GetFileState(string path) => FileStates.GetOrAdd(Path.GetFullPath(path), _ => new FileState());

    // 实例和旧配置迁移必须区分缺失与读取失败，防止把未读到的用户数据当成默认配置保存。
    public static JsonLoadStatus TryLoadJson<T>(string filePath, out T value, bool protectOnFailure = false,
        params JsonConverter[] converters)
    {
        value = default!;
        var state = GetFileState(filePath);
        try
        {
            string json;
            lock (state.Gate)
            {
                try
                {
                    json = RetryFileAccess(() => File.ReadAllText(filePath));
                }
                catch (FileNotFoundException)
                {
                    if (protectOnFailure) state.WriteBlocked = false;
                    return JsonLoadStatus.Missing;
                }
                catch (DirectoryNotFoundException)
                {
                    if (protectOnFailure) state.WriteBlocked = false;
                    return JsonLoadStatus.Missing;
                }
            }

            // 反序列化可能访问 UI，不得在文件锁内切换线程。
            if (string.IsNullOrWhiteSpace(json)) throw new JsonException("配置文件为空");
            value = TryDeserialize<T>(json, converters);
            if (value is null) throw new JsonException("配置文件内容为 null");
            if (protectOnFailure)
                lock (state.Gate) state.WriteBlocked = false;
            return JsonLoadStatus.Success;
        }
        catch (Exception ex)
        {
            if (protectOnFailure)
                lock (state.Gate) state.WriteBlocked = true;
            LoggerHelper.Error($"配置加载失败：{Path.GetFileName(filePath)}，保留原文件", ex);
            return JsonLoadStatus.Failed;
        }
    }

    public static string ReadJsonText(string filePath)
    {
        var state = GetFileState(filePath);
        lock (state.Gate) return RetryFileAccess(() => File.ReadAllText(filePath));
    }

    internal static void BlockWrites(string filePath)
    {
        var state = GetFileState(filePath);
        lock (state.Gate) state.WriteBlocked = true;
    }

    internal static bool TryDeleteJson(string filePath)
    {
        var state = GetFileState(filePath);
        Interlocked.Increment(ref state.LatestSave);
        lock (state.Gate)
        {
            if (state.WriteBlocked) return false;
            return RetryFileAccess(() => { File.Delete(filePath); return true; });
        }
    }

    public static bool TrySaveJsonText(string filePath, string json)
    {
        var state = GetFileState(filePath);
        return SaveJsonCore(filePath, json, [], state, Interlocked.Increment(ref state.LatestSave), false, json);
    }

    // 保存调用先取得序号，再序列化；延迟的 UI 重试沿用原序号，不能覆盖较新的配置。
    public static void SaveJson<T>(string filePath, T config, params JsonConverter[] converters)
    {
        var state = GetFileState(filePath);
        SaveJsonCore(filePath, config, converters, state, Interlocked.Increment(ref state.LatestSave), true);
    }

    // 迁移只接受同步提交成功，不能把排队中的 UI 重试视为已落盘。
    public static bool TrySaveJson<T>(string filePath, T config, params JsonConverter[] converters)
    {
        var state = GetFileState(filePath);
        return SaveJsonCore(filePath, config, converters, state, Interlocked.Increment(ref state.LatestSave), false);
    }

    private static bool SaveJsonCore<T>(string filePath, T config, JsonConverter[] converters,
        FileState state, long sequence, bool allowUiRetry, string? serializedJson = null)
    {
        string? tempPath = null;
        try
        {
            if (Volatile.Read(ref state.LatestSave) != sequence) return false;
            var json = serializedJson ?? TrySerialize(config, converters);
            lock (state.Gate)
            {
                if (state.WriteBlocked)
                {
                    LoggerHelper.Warning($"配置尚未成功读取，已阻止覆盖：{Path.GetFileName(filePath)}");
                    return false;
                }
                if (Volatile.Read(ref state.LatestSave) != sequence) return false;
                filePath = Path.GetFullPath(filePath);
                EnsureDirectory(filePath);
                tempPath = Path.Combine(Path.GetDirectoryName(filePath)!, $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = new UTF8Encoding(false).GetBytes(json);
                    stream.Write(bytes);
                    stream.Flush(true);
                }

                return RetryFileAccess(() =>
                {
                    if (Volatile.Read(ref state.LatestSave) != sequence) return false;
                    // 同目录替换只在提交瞬间改变目标文件，失败时原文件保持完整。
                    if (File.Exists(filePath)) File.Replace(tempPath, filePath, null);
                    else File.Move(tempPath, filePath);
                    return true;
                });
            }
        }
        catch (Exception ex) when (allowUiRetry && IsThreadAccessException(ex))
        {
            // 此处已经离开所有文件锁，不同步等待 UI，避免与 UI 保存互锁。
            DispatcherHelper.PostOnMainThread(() => SaveJsonCore(filePath, config, converters, state, sequence, false, serializedJson));
            return false;
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"配置保存失败：{Path.GetFileName(filePath)}，保留原文件", ex);
            return false;
        }
        finally
        {
            if (tempPath != null)
                try { File.Delete(tempPath); }
                catch (Exception ex) { LoggerHelper.Warning($"配置临时文件清理失败：{Path.GetFileName(tempPath)}，原因：{ex.Message}"); }
        }
    }

    private static T RetryFileAccess<T>(Func<T> action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return action(); }
            catch (IOException ex) when (attempt < 5 && (ex.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(30 * (attempt + 1));
            }
        }
    }

    // 加载配置（基于LoadJson）
    public static T LoadConfig<T>(string configName, T defaultValue = default, params JsonConverter[] converters)
    {
        var filePath = GetConfigPath(configName);
        return LoadJson(filePath, defaultValue, converters);
    }

    // 保存配置（基于SaveJson）
    public static void SaveConfig<T>(string configName, T config, params JsonConverter[] converters)
    {
        var filePath = GetConfigPath(configName);
        SaveJson(filePath, config, converters);
    }

    // 辅助方法：确保目录存在
    private static void EnsureDirectory(string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            LoggerHelper.Info($"自动创建配置目录：{directory}");
        }
    }

    // 辅助方法：获取配置文件路径
    private static string GetConfigPath(string configName)
    {
        AppPaths.Initialize();
        if (!Directory.Exists(AppPaths.ConfigDirectory))
            Directory.CreateDirectory(AppPaths.ConfigDirectory);
        return Path.Combine(AppPaths.ConfigDirectory, $"{configName}.json");
    }

    // 辅助方法：尝试序列化（带线程错误检测）
    private static string TrySerialize<T>(T value, JsonConverter[] converters)
    {
        var settings = GetSerializerSettings(converters);
        return JsonConvert.SerializeObject(value, settings);
    }

    // 辅助方法：尝试反序列化（带线程错误检测）
    private static T? TryDeserialize<T>(string json, JsonConverter[] converters)
    {
        var settings = GetDeserializerSettings(converters);
        return JsonConvert.DeserializeObject<T>(json, settings);
    }

    // 辅助方法：创建JSON序列化设置
    private static JsonSerializerSettings GetSerializerSettings(JsonConverter[] converters)
    {
        var settings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
            DefaultValueHandling = DefaultValueHandling.Ignore
        };
        if (converters is { Length: > 0 })
        {
            settings.Converters.AddRange(converters);
        }
        return settings;
    }
    
    private static JsonSerializerSettings GetDeserializerSettings(JsonConverter[] converters)
    {
        var settings = new JsonSerializerSettings();
        if (converters is { Length: > 0 })
        {
            settings.Converters.AddRange(converters);
        }
        return settings;
    }
    
    // 辅助方法：判断是否为线程访问错误
    private static bool IsThreadAccessException(Exception ex)
    {
        // 检查是否为Avalonia线程访问异常
        return ex is InvalidOperationException 
            && ex.Message.Contains("Call from invalid thread") 
            || (ex.InnerException != null && IsThreadAccessException(ex.InnerException));
    }
}
