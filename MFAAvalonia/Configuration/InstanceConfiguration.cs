using MFAAvalonia.Helper;
using MFAAvalonia.Helper.Converters;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;

namespace MFAAvalonia.Configuration;

public sealed class InstanceConfiguration
{
    private readonly string _instanceId;
    private Dictionary<string, object> _config;
    private volatile bool _isDeleted;
    private readonly object _configLock = new();
    private bool _loadFailed;
    private readonly Dictionary<string, object> _startupDefaults = new();

    internal static string InstancesDir => AppPaths.InstancesDirectory;

    public InstanceConfiguration(string instanceId)
    {
        _instanceId = instanceId;
        _config = LoadInstanceConfig();
    }

    /// <summary>
    /// 获取实例配置文件路径：config/instances/{id}.json
    /// </summary>
    public string GetConfigFilePath() =>
        Path.Combine(InstancesDir, $"{_instanceId}.json");

    public bool ConfigFileExists()
        => File.Exists(GetConfigFilePath());

    public bool HasLocalConfigData()
    {
        lock (_configLock) return _config.Count > 0;
    }

    /// <summary>
    /// 加载实例独立配置文件
    /// </summary>
    private Dictionary<string, object> LoadInstanceConfig()
    {
        var status = TryLoadInstanceData(GetConfigFilePath(), out var data, out _);
        _loadFailed = status == JsonHelper.JsonLoadStatus.Failed;
        if (status != JsonHelper.JsonLoadStatus.Success)
        {
            if (status == JsonHelper.JsonLoadStatus.Missing) _startupDefaults.Clear();
            return new Dictionary<string, object>();
        }
        ApplyStartupDefaults();
        return data;
    }

    internal static JsonHelper.JsonLoadStatus TryLoadInstanceData(string path, out Dictionary<string, object> data,
        out string reason)
    {
        var status = JsonHelper.TryLoadJson<Dictionary<string, object>>(path, out data, true);
        reason = status == JsonHelper.JsonLoadStatus.Missing ? "实例文件不存在" : "实例文件读取或解析失败";
        if (status != JsonHelper.JsonLoadStatus.Success) return status;
        foreach (var key in new[] { ConfigurationKeys.InstanceName, ConfigurationKeys.TaskItems, ConfigurationKeys.CurrentTasks })
        {
            if (!data.TryGetValue(key, out var value) || value == null) continue;
            var valid = key == ConfigurationKeys.InstanceName ? value is string : value is JArray;
            if (valid) continue;
            reason = $"{key} 字段类型无效";
            JsonHelper.BlockWrites(path);
            LoggerHelper.Warning($"实例配置结构异常，已阻止覆盖：{Path.GetFileName(path)}，{reason}");
            return JsonHelper.JsonLoadStatus.Failed;
        }
        reason = string.Empty;
        return status;
    }

    private void ApplyStartupDefaults()
    {
        // 只覆盖本次运行的读取结果，不修改用户原值，也不因其他自动保存把覆盖层落盘。
        // 界面显式修改对应字段时移除覆盖，因此仍可在本次运行中调整这两项。
        _startupDefaults.Clear();
        _startupDefaults[ConfigurationKeys.ContinueRunningWhenError] = false;
        _startupDefaults[ConfigurationKeys.AdbControlInputType] = "MinitouchAndAdbKey";
    }

    private void SaveInstanceConfig()
    {
        if (_isDeleted || _loadFailed) return;
        JsonHelper.SaveJson(GetConfigFilePath(), new Dictionary<string, object>(_config),
            new MaaInterfaceSelectAdvancedConverter(false), new MaaInterfaceSelectOptionConverter(false));
    }

    private bool TryGetLocalValue(string key, out object data)
    {
        lock (_configLock)
            return _startupDefaults.TryGetValue(key, out data) || _config.TryGetValue(key, out data);
    }

    private MFAConfiguration GlobalConfig => ConfigurationManager.Current;

    private bool ShouldPersistFallbackValue()
    {
        if (_isDeleted || _loadFailed)
            return false;

        if (_instanceId != "default")
            return true;

        return File.Exists(GetConfigFilePath());
    }

    private void PersistFallbackValue(string key, object? value)
    {
        if (!ShouldPersistFallbackValue())
            return;

        SetValue(key, value);
    }

    public bool ContainsKey(string key)
    {
        lock (_configLock) return _startupDefaults.ContainsKey(key) || _config.ContainsKey(key) || GlobalConfig.ContainsKey(key);
    }

    public void SetValue(string key, object? value)
    {
        lock (_configLock)
        {
            if (value == null || _isDeleted || _loadFailed) return;
            _startupDefaults.Remove(key);
            _config[key] = value;
            SaveInstanceConfig();
        }
    }

    public void RemoveValue(string key)
    {
        lock (_configLock)
        {
            if (_isDeleted || _loadFailed) return;
            var removed = _startupDefaults.Remove(key);
            if (!_config.Remove(key) && !removed) return;
            SaveInstanceConfig();
        }
    }

    public T GetValue<T>(string key, T defaultValue)
    {
        // 优先从实例独立配置读取
        if (TryGetLocalValue(key, out var data))
        {
            var result = ConvertValue<T>(data);
            if (result != null) return result;
        }

        // 回退：从全局 config.json 的旧 scoped key 读取（兼容过渡）
        var scopedKey = $"Instance.{_instanceId}.{key}";
        if (GlobalConfig.ContainsKey(scopedKey))
        {
            var value = GlobalConfig.GetValue<T>(scopedKey, defaultValue);
            // 迁移到实例文件；临时 default 实例不落盘，避免重建 default.json
            PersistFallbackValue(key, value);
            return value;
        }

        // 回退：从 default 实例的 scoped key 读取
        if (_instanceId != "default")
        {
            var defaultScopedKey = $"Instance.default.{key}";
            if (GlobalConfig.ContainsKey(defaultScopedKey))
            {
                var value = GlobalConfig.GetValue<T>(defaultScopedKey, defaultValue);
                PersistFallbackValue(key, value);
                return value;
            }
        }

        // 回退：从全局 config.json 的无前缀 key 读取（最早版本兼容）
        if (GlobalConfig.ContainsKey(key))
        {
            var value = GlobalConfig.GetValue<T>(key, defaultValue);
            PersistFallbackValue(key, value);
            return value;
        }

        return defaultValue;
    }

    public T GetValue<T>(string key, T defaultValue, List<T> whitelist)
    {
        var value = GetValue(key, defaultValue);
        return whitelist.Contains(value) ? value : defaultValue;
    }

    public T GetValue<T>(string key, T defaultValue, Dictionary<object, T> options)
    {
        if (TryGetLocalValue(key, out var data))
        {
            if (options != null && options.TryGetValue(data, out var result))
                return result;
            var converted = ConvertValue<T>(data);
            if (converted != null) return converted;
        }

        // 回退到全局配置
        var scopedKey = $"Instance.{_instanceId}.{key}";
        if (GlobalConfig.ContainsKey(scopedKey))
        {
            var value = GlobalConfig.GetValue<T>(scopedKey, defaultValue, options);
            PersistFallbackValue(key, value);
            return value;
        }

        if (_instanceId != "default")
        {
            var defaultScopedKey = $"Instance.default.{key}";
            if (GlobalConfig.ContainsKey(defaultScopedKey))
            {
                var value = GlobalConfig.GetValue<T>(defaultScopedKey, defaultValue, options);
                PersistFallbackValue(key, value);
                return value;
            }
        }

        if (GlobalConfig.ContainsKey(key))
        {
            var value = GlobalConfig.GetValue<T>(key, defaultValue, options);
            PersistFallbackValue(key, value);
            return value;
        }

        return defaultValue;
    }

    public T GetValue<T>(string key, T defaultValue, T? noValue = default, params JsonConverter[] valueConverters)
    {
        if (TryGetLocalValue(key, out var data))
        {
            try
            {
                var settings = new JsonSerializerSettings();
                foreach (var converter in valueConverters)
                    settings.Converters.Add(converter);
                var result = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(data), settings) ?? defaultValue;
                if (result != null && !result.Equals(noValue))
                    return result;
            }
            catch (Exception e)
            {
                LoggerHelper.Error($"类型转换失败: {e.Message}");
            }
        }

        // 回退到全局配置
        var scopedKey = $"Instance.{_instanceId}.{key}";
        if (GlobalConfig.ContainsKey(scopedKey))
        {
            var value = GlobalConfig.GetValue<T>(scopedKey, defaultValue, noValue, valueConverters);
            PersistFallbackValue(key, value);
            return value;
        }

        if (_instanceId != "default")
        {
            var defaultScopedKey = $"Instance.default.{key}";
            if (GlobalConfig.ContainsKey(defaultScopedKey))
            {
                var value = GlobalConfig.GetValue<T>(defaultScopedKey, defaultValue, noValue, valueConverters);
                PersistFallbackValue(key, value);
                return value;
            }
        }

        if (GlobalConfig.ContainsKey(key))
        {
            var value = GlobalConfig.GetValue<T>(key, defaultValue, noValue, valueConverters);
            PersistFallbackValue(key, value);
            return value;
        }

        return defaultValue;
    }

    public T GetValue<T>(string key, T defaultValue, List<T>? noValue = null, params JsonConverter[] valueConverters)
    {
        if (TryGetLocalValue(key, out var data))
        {
            try
            {
                var settings = new JsonSerializerSettings();
                foreach (var converter in valueConverters)
                    settings.Converters.Add(converter);
                var result = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(data), settings) ?? defaultValue;
                if (noValue == null || !noValue.Contains(result))
                    return result;
            }
            catch (Exception e)
            {
                LoggerHelper.Error($"类型转换失败: {e.Message}");
            }
        }

        // 回退到全局配置
        var scopedKey = $"Instance.{_instanceId}.{key}";
        if (GlobalConfig.ContainsKey(scopedKey))
        {
            var value = GlobalConfig.GetValue<T>(scopedKey, defaultValue, noValue, valueConverters);
            PersistFallbackValue(key, value);
            return value;
        }

        if (_instanceId != "default")
        {
            var defaultScopedKey = $"Instance.default.{key}";
            if (GlobalConfig.ContainsKey(defaultScopedKey))
            {
                var value = GlobalConfig.GetValue<T>(defaultScopedKey, defaultValue, noValue, valueConverters);
                PersistFallbackValue(key, value);
                return value;
            }
        }

        if (GlobalConfig.ContainsKey(key))
        {
            var value = GlobalConfig.GetValue<T>(key, defaultValue, noValue, valueConverters);
            PersistFallbackValue(key, value);
            return value;
        }

        return defaultValue;
    }

    public bool TryGetValue<T>(string key, out T output, params JsonConverter[] valueConverters)
    {
        if (TryGetLocalValue(key, out var data))
        {
            try
            {
                var settings = new JsonSerializerSettings();
                foreach (var converter in valueConverters)
                    settings.Converters.Add(converter);
                output = JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(data), settings) ?? default!;
                return true;
            }
            catch
            {
                // fall through
            }
        }

        // 回退到全局配置
        var scopedKey = $"Instance.{_instanceId}.{key}";
        if (GlobalConfig.TryGetValue(scopedKey, out output, valueConverters))
        {
            PersistFallbackValue(key, output);
            return true;
        }

        if (_instanceId != "default")
        {
            var defaultScopedKey = $"Instance.default.{key}";
            if (GlobalConfig.TryGetValue(defaultScopedKey, out output, valueConverters))
            {
                PersistFallbackValue(key, output);
                return true;
            }
        }

        if (GlobalConfig.TryGetValue(key, out output, valueConverters))
        {
            PersistFallbackValue(key, output);
            return true;
        }

        output = default!;
        return false;
    }

    /// <summary>
    /// 从实例配置文件中快速读取指定 key 的字符串值（不创建完整实例）
    /// </summary>
    public static string ReadValueFromFile(string instanceId, string key, string defaultValue = "")
    {
        var filePath = Path.Combine(InstancesDir, $"{instanceId}.json");
        if (!File.Exists(filePath)) return defaultValue;

        try
        {
            if (TryLoadInstanceData(filePath, out var data, out _) != JsonHelper.JsonLoadStatus.Success) return defaultValue;
            if (data.TryGetValue(key, out var value))
            {
                if (value is string str)
                    return str;

                if (value is JValue jValue)
                    return jValue.ToString();

                if (value != null)
                    return Convert.ToString(value) ?? defaultValue;
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"[实例加载] 读取实例名称失败: {filePath}", ex);
        }

        return defaultValue;
    }

    /// <summary>
    /// 从磁盘重新加载配置（迁移后调用，刷新内存中的过期数据）
    /// </summary>
    public void ReloadFromDisk()
    {
        lock (_configLock)
        {
            var data = LoadInstanceConfig();
            if (!_loadFailed) _config = data;
        }
    }

    /// <summary>
    /// 将当前实例的配置复制到新实例的配置文件（排除实例名称），
    /// 需在新实例创建前调用，确保构造函数能读到完整配置
    /// </summary>
    public void CopyToNewInstance(string targetInstanceId)
    {
        Dictionary<string, object> data;
        lock (_configLock)
        {
            if (_isDeleted || _loadFailed) return;
            data = new Dictionary<string, object>(_config);
        }
        data.Remove(ConfigurationKeys.InstanceName);

        JsonHelper.SaveJson(
            Path.Combine(InstancesDir, $"{targetInstanceId}.json"),
            data,
            new MaaInterfaceSelectAdvancedConverter(false),
            new MaaInterfaceSelectOptionConverter(false));
    }

    /// <summary>
    /// 批量设置配置（用于迁移，只保存一次）
    /// </summary>
    public void SetValues(Dictionary<string, object> values)
    {
        lock (_configLock)
        {
            if (_isDeleted || _loadFailed) return;
            foreach (var kvp in values)
            {
                _startupDefaults.Remove(kvp.Key);
                _config[kvp.Key] = kvp.Value;
            }
            SaveInstanceConfig();
        }
    }

    /// <summary>
    /// 删除实例配置文件
    /// </summary>
    public void DeleteConfigFile()
    {
        lock (_configLock)
        {
            if (_loadFailed) return;
            // 同时失效已排队的旧 UI 保存，防止删除后又被旧快照重建。
            if (JsonHelper.TryDeleteJson(GetConfigFilePath())) _isDeleted = true;
        }
    }

    /// <summary>
    /// 反序列化时使用的自定义转换器（与 SaveInstanceConfig 保持一致，确保读写对称）
    /// </summary>
    private static readonly JsonSerializerSettings DeserializeSettings = new()
    {
        Converters =
        {
            new MaaInterfaceSelectAdvancedConverter(false),
            new MaaInterfaceSelectOptionConverter(false),
        }
    };

    private static T? ConvertValue<T>(object data)
    {
        try
        {
            if (data is long longValue && typeof(T) == typeof(int))
                return (T)(object)Convert.ToInt32(longValue);

            if (data is T t)
                return t;

            if (data is JArray jArray)
                return JsonConvert.DeserializeObject<T>(jArray.ToString(), DeserializeSettings);

            if (data is JObject jObject)
                return JsonConvert.DeserializeObject<T>(jObject.ToString(), DeserializeSettings);
        }
        catch (Exception e)
        {
            LoggerHelper.Error("在进行类型转换时发生错误!", e);
        }

        return default;
    }
}
