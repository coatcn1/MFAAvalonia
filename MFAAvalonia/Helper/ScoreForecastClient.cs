using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace MFAAvalonia.Helper;

public sealed record ScoreForecastRow(int Tier, long Current, long Predicted, long LastReportMs)
{
    public ScoreForecastPoint[] History { get; init; } = [];
    public string Rank => $"T{Tier}";
    public string CurrentText => Current.ToString("N0", CultureInfo.InvariantCulture);
    public string PredictedText => Predicted.ToString("N0", CultureInfo.InvariantCulture);
    public string GrowthText => $"+{(Predicted - Current).ToString("N0", CultureInfo.InvariantCulture)}";
    public string LastReportText => ScoreForecastResult.BeijingTime(LastReportMs);
}

public sealed record ScoreForecastPoint(long Time, long Ep);

internal sealed record ScoreForecastResult(int EventId, string EventName, string EventType,
    string Source, string Model, long IssuedAt, long EndAt, ScoreForecastRow[] Rows, string[] Warnings)
{
    public long StartAt { get; init; }
    public string ChartNotice { get; init; } = "当前组件未提供历史曲线，仍可查看数字结果。";
    public string Reason { get; init; } = "";
    public string EstimateMode { get; init; } = "";
    public static string BeijingTime(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value)
        .ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

internal sealed class ScoreForecastSourceUnavailableException(string message) : InvalidOperationException(message);

internal static class ScoreForecastClient
{
    private static readonly UTF8Encoding PipeEncoding = new(false, true);

    public static Task<ScoreForecastResult[]> LoadHistoryAsync(string model, string source, CancellationToken token) =>
        LoadHistoryAsync(model, source, AppContext.BaseDirectory, token);

    internal static async Task<ScoreForecastResult[]> LoadHistoryAsync(string model, string source, string baseDirectory, CancellationToken token)
    {
        if (model is not ("mashiro" or "rui" or "nanami" or "r261" or "r301") || source is not ("bestdori" or "hhwx"))
            throw new InvalidDataException("预测模型或数据来源无效");
        var directory = Path.Combine(baseDirectory, "config", "score-forecast", $"{source}-{model}");
        var files = new List<(string Path, bool Legacy)>();
        // 枚举和解析都留在后台；单条损坏不阻断其余历史，也不触发联网。
        return await Task.Run(async () =>
        {
            try
            {
                if (Directory.Exists(directory)) files.AddRange(Directory.EnumerateFiles(directory, "*.json").Select(path => (path, false)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            files.Add((Path.Combine(baseDirectory, "debug", "score-forecast", $"{(source == "bestdori" ? "Bestdori" : "HHWX")}-{model}.json"), true));
            var results = new List<ScoreForecastResult>();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var json = await File.ReadAllTextAsync(file.Path, PipeEncoding, token).ConfigureAwait(false);
                    if (file.Legacy)
                    {
                        var envelope = JObject.Parse(json);
                        if (envelope["result"] is not JObject result) continue;
                        json = result.ToString(Newtonsoft.Json.Formatting.None);
                    }
                    results.Add(Parse(json, 0, model, source));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                    or Newtonsoft.Json.JsonException or ArgumentException or OverflowException or FormatException or InvalidCastException) { }
            }
            return results.OrderByDescending(result => result.IssuedAt).ThenByDescending(result => result.EventId)
                .DistinctBy(result => (result.IssuedAt, result.EventId)).Take(50).ToArray();
        }, token).ConfigureAwait(false);
    }

    internal static ProcessStartInfo CreateStartInfo(JObject config, string baseDirectory, string model, string source)
    {
        if (model is not ("mashiro" or "rui" or "nanami" or "r261" or "r301") || source is not ("bestdori" or "hhwx"))
            throw new InvalidDataException("预测模型或数据来源无效");
        var python = config.Value<string>("child_exec");
        if (string.IsNullOrWhiteSpace(python)) throw new InvalidDataException("部署配置缺少 Python 路径，请重新部署");
        var manager = config["child_args"]?.Values<string>().FirstOrDefault(value =>
            string.Equals(Path.GetFileName(value), "profile_manager.py", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(manager)) throw new InvalidDataException("部署配置缺少 Agent 路径，请重新部署");
        var script = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manager, baseDirectory))!, "score_forecast.py");
        if (!File.Exists(script)) throw new FileNotFoundException("未找到分数预测组件，请重新部署", script);
        var info = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = PipeEncoding,
            // 标准错误只用于诊断，解码容错不影响 stdout 的严格 JSON 协议。
            StandardErrorEncoding = new UTF8Encoding(false), WorkingDirectory = baseDirectory
        };
        foreach (var argument in new[] { "-X", "utf8", script, "--model", model, "--source", source })
            info.ArgumentList.Add(argument);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        return info;
    }

    public static async Task<ScoreForecastResult> FetchAsync(string model, string source, CancellationToken token)
    {
        var directory = AppContext.BaseDirectory;
        var configPath = Path.Combine(directory, "profile-manager.json");
        if (!File.Exists(configPath)) throw new FileNotFoundException("未找到部署配置，请重新部署预测组件");
        var config = JObject.Parse(await File.ReadAllTextAsync(configPath, token).ConfigureAwait(false));
        return await RunAsync(CreateStartInfo(config, directory, model, source), model, source,
            TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
    }

    internal static async Task<ScoreForecastResult> RunAsync(ProcessStartInfo info, string model,
        string source, TimeSpan limit, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        using var child = new CancelableChildProcess(info, timeout.Token);
        var process = child.Process;
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            // 同时观察管道与退出；坏字节导致读取失败时立即杀树，避免写满管道后死锁。
            var pending = new List<Task> { stdout, stderr, process.WaitForExitAsync(timeout.Token) };
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                await completed.ConfigureAwait(false);
                pending.Remove(completed);
            }
            child.Token.ThrowIfCancellationRequested();
            return Parse(await stdout.ConfigureAwait(false), process.ExitCode, model, source);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !BestdoriUpdateService.Shared.ShutdownToken.IsCancellationRequested)
        {
            throw new TimeoutException("预测请求超过 60 秒，已终止计算，请稍后重试");
        }
        finally
        {
            CancelableChildProcess.Terminate(process);
            try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); }
            catch { }
        }
    }

    internal static ScoreForecastResult Parse(string stdout, int exitCode, string requestedModel, string requestedSource)
    {
        JObject data;
        try { data = JObject.Parse(stdout); }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException)
        { throw new InvalidDataException("预测组件返回的数据格式错误，请重新部署或稍后重试", ex); }
        if (data.Value<bool?>("ok") != true)
        {
            var error = data.Value<string>("error") ?? "预测不可用，请稍后重试";
            if (data["ok"]?.Type == JTokenType.Boolean && !data.Value<bool>("ok")
                && data["retry_source"]?.Type == JTokenType.Boolean && data.Value<bool>("retry_source"))
                throw new ScoreForecastSourceUnavailableException(error);
            throw new InvalidOperationException(error);
        }
        if (exitCode != 0) throw new InvalidDataException("预测组件异常退出，请稍后重试");
        long Integer(JToken? value) => value?.Type == JTokenType.Integer
            ? value.Value<long>() : throw new InvalidDataException("预测结果缺少有效的整数数据");
        string Text(string key) => data[key]?.Type == JTokenType.String && !string.IsNullOrWhiteSpace(data.Value<string>(key))
            ? data.Value<string>(key)! : throw new InvalidDataException("预测结果缺少活动或模型信息");
        var model = Text("model");
        var source = Text("source");
        if (model != requestedModel || !source.Equals(requestedSource, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("返回的模型或来源与本次选择不符，请重新刷新");
        var issued = Integer(data["issued_at"]);
        var end = Integer(data["end_at"]);
        var id = Integer(data["event_id"]);
        if (id is <= 0 or > int.MaxValue || issued <= 0 || end <= issued || end > 253402300799999L)
            throw new InvalidDataException("预测结果的活动时间无效");
        var estimateMode = data["estimate_mode"]?.Type == JTokenType.String ? data.Value<string>("estimate_mode")! : "";
        if (model == "nanami" && end - issued > TimeSpan.FromHours(72).TotalMilliseconds && estimateMode != "early_extension")
            throw new InvalidDataException("Nanami 超过末 72 小时的预测须明确标记早期扩展");
        if (data["rows"] is not JArray rows || rows.Count != 4)
            throw new InvalidDataException("预测结果缺少完整四档数据");
        var result = rows.Select(row => new ScoreForecastRow(checked((int)Integer(row["tier"])),
            Integer(row["current"]), Integer(row["predicted"]), Integer(row["last_report_ms"])))
            .OrderBy(row => row.Tier).ToArray();
        if (!result.Select(row => row.Tier).SequenceEqual(new[] { 500, 1000, 1500, 2000 })
            || result.Any(row => row.Current < 0 || row.Predicted < row.Current || row.LastReportMs <= 0 || row.LastReportMs > issued)
            || result.Zip(result.Skip(1)).Any(pair => pair.First.Predicted < pair.Second.Predicted || pair.First.Current < pair.Second.Current))
            throw new InvalidDataException("预测结果的榜序、现分或报点时间异常");
        long start = 0;
        var chartNotice = "当前组件未提供历史曲线，仍可查看数字结果。";
        // 新字段只出现一部分属于协议故障，不能与完整旧协议混为一谈；附加曲线故障不丢数字。
        if (data.ContainsKey("start_at") || rows.Any(row => row["history"] != null))
        {
            try
            {
                start = Integer(data["start_at"]);
                if (start <= 0 || start >= issued) throw new InvalidDataException("活动开始时间无效");
                result = result.Select(row =>
                {
                    var raw = rows.Single(item => Integer(item["tier"]) == row.Tier)["history"];
                    if (raw is not JArray history || history.Count == 0)
                        throw new InvalidDataException($"{row.Rank} 缺少历史报点");
                    var points = history.Select(item => item is JArray point && point.Count == 2
                        ? new ScoreForecastPoint(Integer(point[0]), Integer(point[1]))
                        : throw new InvalidDataException($"{row.Rank} 历史报点格式无效")).ToArray();
                    if (points.Any(point => point.Time < start || point.Time > issued || point.Ep < 0)
                        || points.Zip(points.Skip(1)).Any(pair => pair.First.Time >= pair.Second.Time)
                        || points[^1].Time != row.LastReportMs || points[^1].Ep != row.Current)
                        throw new InvalidDataException($"{row.Rank} 历史时间或末次报点不符");
                    return row with { History = points };
                }).ToArray();
                chartNotice = "";
            }
            catch (Exception ex) when (ex is InvalidDataException or OverflowException)
            {
                start = 0;
                result = result.Select(row => row with { History = [] }).ToArray();
                chartNotice = $"曲线数据异常，已隐藏曲线：{ex.Message}。数字结果仍可查看。";
            }
        }
        return new ScoreForecastResult((int)id, Text("event_name"), Text("event_type"), source, model,
            issued, end, result, data["warnings"] is JArray warnings ? warnings.Values<string>().Where(value => !string.IsNullOrWhiteSpace(value)).ToArray()! : [])
        { StartAt = start, ChartNotice = chartNotice, Reason = data["reason"]?.Type == JTokenType.String ? data.Value<string>("reason")! : "", EstimateMode = estimateMode };
    }
}
