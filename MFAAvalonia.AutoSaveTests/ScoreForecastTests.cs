using System.Diagnostics;
using System.Text;
using MFAAvalonia.Controls;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

static class ScoreForecastTests
{
    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static JObject Response(string model = "mashiro", string source = "Bestdori") => new()
    {
        ["ok"] = true, ["event_id"] = 331, ["event_name"] = "中文活动 · 星光♪",
        ["event_type"] = "story", ["source"] = source, ["model"] = model,
        ["issued_at"] = 1796558400000L, ["end_at"] = 1796731200000L,
        ["rows"] = new JArray(new[] { 500, 1000, 1500, 2000 }.Select((tier, index) => new JObject
        {
            ["tier"] = tier, ["current"] = 4000000 - index * 500000,
            ["predicted"] = 5000000 - index * 500000, ["last_report_ms"] = 1796558340000L
        })),
        ["warnings"] = new JArray("公开榜线可能延迟")
    };

    private static ScoreForecastResult Parsed(string model = "mashiro", string source = "Bestdori") =>
        ScoreForecastClient.Parse(Response(model, source).ToString(Formatting.None), 0, model, source.ToLowerInvariant());

    private static JObject ResponseWithHistory(string model = "mashiro")
    {
        var response = Response(model);
        var issued = response.Value<long>("issued_at");
        var start = issued - 24 * 3600000L;
        response["start_at"] = start;
        response["reason"] = "后台校验通过：当前同站报点可用。";
        foreach (var row in (JArray)response["rows"]!)
            row["history"] = new JArray(new JArray(start + 3600000, row.Value<long>("current") / 5),
                new JArray(issued - 10 * 3600000, row.Value<long>("current") / 2),
                new JArray(row.Value<long>("last_report_ms"), row.Value<long>("current")));
        return response;
    }

    private static void Reject(JObject response, string reason, int exitCode = 0)
    {
        try
        {
            ScoreForecastClient.Parse(response.ToString(Formatting.None), exitCode, "mashiro", "bestdori");
            throw new Exception("accepted invalid forecast: " + reason);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { }
    }

    public static async Task RunAsync()
    {
        var parsed = Parsed();
        Assert(parsed.EventName == "中文活动 · 星光♪" && parsed.Rows[2].Rank == "T1500", "UTF-8 activity or rank lost");
        Assert(parsed.Rows[2].GrowthText == "+1,000,000", "growth must subtract current from terminal");
        Assert(ScoreForecastResult.BeijingTime(0) == "1970-01-01 08:00:00", "display must use Beijing time independently of host zone");
        foreach (var model in new[] { "mashiro", "rui", "nanami", "r261", "r301" })
            Assert(Parsed(model, "HHWX").Model == model, "actual model/source label changed");
        var response = Response(); response["rows"]![2]!["predicted"] = 1; Reject(response, "terminal below current");
        response = Response(); response["rows"]![2]!["tier"] = 1000; Reject(response, "duplicate tier");
        response = Response(); response["rows"]![2]!["last_report_ms"] = 1796558400001L; Reject(response, "future report");
        response = Response(); response["rows"]![2]!["current"] = "2000"; Reject(response, "string EP");
        response = Response(); response["model"] = "rui"; Reject(response, "mislabeled fallback");
        response = Response(); response["source"] = "HHWX"; Reject(response, "mixed source");
        response = Response(); ((JArray)response["rows"]!).RemoveAt(0); Reject(response, "missing tier");
        Reject(Response(), "nonzero exit", 1);
        Reject(new JObject { ["ok"] = false, ["error"] = "当前没有活动" }, "backend failure", 1);
        response = Response("nanami"); response["end_at"] = 1796558400000L + 73 * 3600000L;
        try { ScoreForecastClient.Parse(response.ToString(Formatting.None), 0, "nanami", "bestdori"); throw new Exception("early Nanami accepted"); }
        catch (InvalidDataException) { }
        response["estimate_mode"] = "early_extension";
        Assert(ScoreForecastClient.Parse(response.ToString(Formatting.None), 0, "nanami", "bestdori").EstimateMode == "early_extension",
            "explicit early Nanami extension was rejected or lost its label");

        await LocalHistoryAsync();
        await HistorySelectionAndRacesAsync();
        await ResultDisplayContextAsync();
        await SourceFallbackAsync();
        await SelectionAndCancellationAsync();
        await ResearchModelSelectionAsync();
        await ChartProtocolAndSelectionAsync();
        await PathResolutionAsync();
        await ProcessProtocolAsync();
        Console.WriteLine("Score forecast tests passed (five models, explicit early Nanami, local/legacy history, retention/deduplication, selection/cancel races, one-shot source fallback, charts, UTF-8 and process cleanup)");
    }

    private static async Task SelectionAndCancellationAsync()
    {
        var completion = new TaskCompletionSource<ScoreForecastResult>();
        CancellationToken observed = default;
        var calls = 0;
        var model = new ScoreForecastSettingsUserControlModel((_, _, token) => { calls++; observed = token; return completion.Task; });
        Assert(model.SelectedModelIndex == 0 && model.Models[0] == "Mashiro" && !model.HasResult
            && !model.IsResearchModel && calls == 0, "default must be manual Mashiro without eager request");
        var running = model.RefreshCommand.ExecuteAsync(null);
        Assert(model.IsBusy && !model.RefreshCommand.CanExecute(null), "refresh must prevent duplicate request");
        model.SelectedSourceIndex = 1;
        Assert(observed.IsCancellationRequested && !model.HasResult, "source change did not cancel/clear old request");
        completion.SetResult(ScoreForecastClient.Parse(ResponseWithHistory().ToString(Formatting.None), 0, "mashiro", "bestdori"));
        await running;
        Assert(calls == 1 && !model.HasResult && !model.IsBusy && !model.HasChart && model.ChartRow == null, "stale source result or chart was published");
        model = new ScoreForecastSettingsUserControlModel((_, _, _) => Task.FromResult(Parsed()));
        await model.RefreshCommand.ExecuteAsync(null);
        Assert(model.HasResult && model.FeaturedText.Contains("T1500") && model.ProvenanceText.Contains("Mashiro"), "successful result missing display");
        model.SelectedModelIndex = 1;
        Assert(!model.HasResult && model.Rows.Length == 0, "model change left stale data visible");
        model = new ScoreForecastSettingsUserControlModel(async (_, _, token) => { await Task.Delay(10000, token); return Parsed(); });
        running = model.RefreshCommand.ExecuteAsync(null);
        model.Cancel();
        await running;
        Assert(!model.IsBusy && !model.HasResult && model.StatusText.Contains("取消"), "cancel did not restore idle state");
    }

    private static async Task ResearchModelSelectionAsync()
    {
        foreach (var (index, name, id) in new[] { (3, "R261", "r261"), (4, "R301", "r301") })
        foreach (var (sourceIndex, source) in new[] { (0, "bestdori"), (1, "hhwx") })
        {
            var calls = 0;
            var model = new ScoreForecastSettingsUserControlModel((actualModel, actualSource, _) =>
            {
                calls++;
                Assert(actualModel == id && actualSource == source, "research selection changed CLI model/source identity");
                return Task.FromResult(Parsed(id, source));
            });
            model.SelectedModelIndex = index;
            model.SelectedSourceIndex = sourceIndex;
            Assert(model.Models[index] == name && model.IsResearchModel && calls == 0,
                "research model selection must show guidance without automatic query");
            Assert(model.ResearchModelHint.Contains("随时刷新") && !model.ResearchModelHint.Contains("依次手动"),
                "research guidance still requires sequential manual check-ins");
            await model.RefreshCommand.ExecuteAsync(null);
            Assert(calls == 1 && model.HasResult && model.Rows.Length == 4 && model.ProvenanceText.Contains(name),
                "research result missing exact model name or four tiers");
            model.SelectedModelIndex = 0;
            Assert(!model.IsResearchModel && !model.HasResult && calls == 1, "switching back to Mashiro must clear research result without querying");

            var detail = $"{name} 余 48 小时预测未签发：缺少同站余 72 小时记录。\n" + new string('详', 300) + "\n不可补算。";
            model = new ScoreForecastSettingsUserControlModel((actualModel, actualSource, _) =>
            {
                var failure = new JObject { ["ok"] = false, ["error"] = detail };
                return Task.FromResult(ScoreForecastClient.Parse(failure.ToString(Formatting.None), 1, actualModel, actualSource));
            });
            model.SelectedModelIndex = index;
            model.SelectedSourceIndex = sourceIndex;
            await model.RefreshCommand.ExecuteAsync(null);
            Assert(!model.HasResult && model.Rows.Length == 0 && model.StatusText == "查询未完成：" + detail,
                "research rejection must show complete backend error without publishing a forecast");
        }
    }

    private static async Task LocalHistoryAsync()
    {
        var directory = Path.GetFullPath(Path.Combine(".local", "forecast-history-" + Guid.NewGuid().ToString("N")));
        var archive = Path.Combine(directory, "config", "score-forecast", "bestdori-mashiro");
        var legacy = Path.Combine(directory, "debug", "score-forecast");
        Directory.CreateDirectory(archive);
        Directory.CreateDirectory(legacy);
        try
        {
            for (var i = 0; i < 54; i++)
            {
                var data = ResponseWithHistory(); data["issued_at"] = data.Value<long>("issued_at") + i;
                await File.WriteAllTextAsync(Path.Combine(archive, $"{data.Value<long>("issued_at")}-331.json"), data.ToString());
            }
            var latest = ResponseWithHistory(); latest["issued_at"] = latest.Value<long>("issued_at") + 53;
            await File.WriteAllTextAsync(Path.Combine(legacy, "Bestdori-mashiro.json"), new JObject { ["result"] = latest }.ToString());
            await File.WriteAllTextAsync(Path.Combine(archive, "broken.json"), "not json");
            await File.WriteAllTextAsync(Path.Combine(archive, "wrong-source.json"), Response("mashiro", "HHWX").ToString());
            var records = await ScoreForecastClient.LoadHistoryAsync("mashiro", "bestdori", directory, default);
            Assert(records.Length == 50 && records[0].IssuedAt == latest.Value<long>("issued_at")
                && records[^1].IssuedAt == latest.Value<long>("issued_at") - 49,
                "local archive failed sorting, retention, deduplication or malformed/source isolation");
            Assert((await ScoreForecastClient.LoadHistoryAsync("mashiro", "hhwx", directory, default)).Length == 0,
                "history leaked across sources");
            Assert((await ScoreForecastClient.LoadHistoryAsync("rui", "bestdori", directory, default)).Length == 0,
                "history leaked across models");
            Directory.Delete(archive, true);
            records = await ScoreForecastClient.LoadHistoryAsync("mashiro", "bestdori", directory, default);
            Assert(records.Length == 1 && records[0].Rows[2].History.Length == 3, "legacy result envelope was not recovered");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task HistorySelectionAndRacesAsync()
    {
        var older = ScoreForecastClient.Parse(ResponseWithHistory().ToString(), 0, "mashiro", "bestdori");
        var newer = older with { IssuedAt = older.IssuedAt + 1000, EventId = 332 };
        var completion = new TaskCompletionSource<ScoreForecastResult>();
        var calls = 0;
        var model = new ScoreForecastSettingsUserControlModel((_, _, _) => { calls++; return completion.Task; },
            (_, _, _) => Task.FromResult(new[] { newer, older }));
        await model.LoadHistoryAsync();
        Assert(calls == 0 && model.HasResult && model.IsHistoricalRecord && model.HistoryRecords.Length == 2
            && model.EventText.Contains("332") && model.RecordText.Contains("本地历史") && model.CurrentPointText.Contains("当时"),
            "entering page should show local history without a network request or live label");
        Assert(model.RemainingText.Contains("已结束") && model.RemainingText.Contains("起报时"), "ended history lost original issuance context");
        model.SelectedRecordIndex = 1;
        model.SelectedTierIndex = 0;
        Assert(model.EventText.Contains("331") && model.ChartRow?.Tier == 500 && model.HistoryRecords[0].Label.Contains("T500"),
            "record/tier selection did not update chart and compact labels");
        var pending = model.RefreshCommand.ExecuteAsync(null);
        Assert(model.HasResult && model.EventText.Contains("331"), "refresh erased matching saved result");
        completion.SetException(new InvalidOperationException("offline"));
        await pending;
        Assert(model.HasResult && model.EventText.Contains("331") && model.StatusText.Contains("offline"), "failed refresh discarded historical selection");
        completion = new TaskCompletionSource<ScoreForecastResult>();
        pending = model.RefreshCommand.ExecuteAsync(null);
        model.Cancel();
        completion.SetResult(newer);
        await pending;
        Assert(model.HasResult && model.EventText.Contains("331") && model.IsHistoricalRecord, "cancel discarded or replaced local result");

        var firstLoad = new TaskCompletionSource<ScoreForecastResult[]>();
        var next = Parsed("rui", "HHWX");
        model = new ScoreForecastSettingsUserControlModel((_, _, _) => Task.FromResult(next),
            (id, site, _) => id == "rui" && site == "hhwx" ? Task.FromResult(new[] { next }) : firstLoad.Task);
        var loading = model.LoadHistoryAsync();
        model.SelectedModelIndex = 1;
        model.SelectedSourceIndex = 1;
        await model.LoadHistoryAsync();
        firstLoad.SetResult(new[] { older });
        await loading;
        Assert(model.HasResult && model.ProvenanceText.Contains("HHWX") && model.ProvenanceText.Contains("Rui")
            && model.HistoryRecords.Length == 1, "late local load crossed model/source selection");
        await model.RefreshCommand.ExecuteAsync(null);
        Assert(!model.IsHistoricalRecord && model.HistoryRecords.Length == 1 && model.RecordText.Contains("本次联网"),
            "successful refresh failed immediate display or duplicated existing record");
        await model.LoadHistoryAsync();
        Assert(!model.IsHistoricalRecord && model.RecordText.Contains("本次联网"), "late local reload relabeled fresh network result");

        var lateHistory = new TaskCompletionSource<ScoreForecastResult[]>();
        model = new ScoreForecastSettingsUserControlModel((_, _, _) => throw new InvalidOperationException("offline"),
            (_, _, _) => lateHistory.Task);
        loading = model.LoadHistoryAsync();
        await model.RefreshCommand.ExecuteAsync(null);
        lateHistory.SetResult(new[] { older });
        await loading;
        Assert(model.HasResult && model.IsHistoricalRecord && model.StatusText.Contains("offline"),
            "late history load hid the failed network request or lost the saved result");
    }

    private static async Task SourceFallbackAsync()
    {
        foreach (var enabled in new[] { true, false })
        {
            var calls = new List<string>();
            var model = new ScoreForecastSettingsUserControlModel((id, source, _) =>
            {
                calls.Add(source);
                if (source == "bestdori") throw new ScoreForecastSourceUnavailableException("T500 已超过 3 小时未更新，请切换来源");
                return Task.FromResult(Parsed(id, "HHWX"));
            }, (_, _, _) => Task.FromResult(new[] { Parsed() }));
            Assert(model.AllowSourceFallback, "source fallback must default on");
            model.AllowSourceFallback = enabled;
            await model.LoadHistoryAsync();
            await model.RefreshCommand.ExecuteAsync(null);
            Assert(calls.Count == (enabled ? 2 : 1) && model.HasResult, "source fallback switch ignored or old record erased");
            Assert(model.SelectedSourceIndex == (enabled ? 1 : 0), "selected source not committed with successful fallback");
            Assert(enabled ? model.ProvenanceText.Contains("HHWX") && model.StatusText.Contains("Bestdori")
                && model.StatusText.Contains("停更") && model.StatusText.Contains("已改用 HHWX") && !model.StatusText.Contains("请切换来源")
                && model.HistoryRecords.All(item => item.Result.Source == "HHWX") : model.IsHistoricalRecord,
                "fallback leaked previous source history or failed to explain the actual source");
        }
        var count = 0;
        var ordinary = new ScoreForecastSettingsUserControlModel((_, _, _) => { count++; throw new InvalidOperationException("普通失败"); });
        await ordinary.RefreshCommand.ExecuteAsync(null);
        Assert(count == 1, "ordinary failure caused source retry");

        var completion = new TaskCompletionSource<ScoreForecastResult>();
        var raced = new ScoreForecastSettingsUserControlModel((id, source, _) =>
        {
            if (source == "bestdori") throw new ScoreForecastSourceUnavailableException("过期");
            return completion.Task;
        });
        var running = raced.RefreshCommand.ExecuteAsync(null);
        raced.SelectedModelIndex = 1;
        completion.SetResult(Parsed("mashiro", "HHWX"));
        await running;
        Assert(!raced.HasResult && raced.SelectedSourceIndex == 0, "late fallback overwrote user's model/source choice");

        var failed = new ScoreForecastSettingsUserControlModel((_, _, _) => throw new ScoreForecastSourceUnavailableException("过期"),
            (_, _, _) => Task.FromResult(new[] { Parsed() }));
        await failed.LoadHistoryAsync();
        await failed.RefreshCommand.ExecuteAsync(null);
        Assert(failed.HasResult && failed.SelectedSourceIndex == 0 && failed.IsHistoricalRecord
            && failed.StatusText.Contains("已尝试 HHWX") && failed.StatusText.Contains("自动换站未完成"),
            "failed second source erased original local history");
        try
        {
            ScoreForecastClient.Parse(new JObject { ["ok"] = false, ["retry_source"] = true, ["error"] = "过期" }.ToString(), 1, "mashiro", "bestdori");
            throw new Exception("retry source protocol not detected");
        }
        catch (ScoreForecastSourceUnavailableException) { }
        try
        {
            ScoreForecastClient.Parse(new JObject { ["retry_source"] = true, ["error"] = "坏协议" }.ToString(), 1, "mashiro", "bestdori");
            throw new Exception("missing ok flag accepted");
        }
        catch (ScoreForecastSourceUnavailableException) { throw new Exception("missing explicit ok:false triggered retry"); }
        catch (InvalidOperationException) { }
    }

    private static async Task ResultDisplayContextAsync()
    {
        var fail = false;
        var result = Parsed() with { EstimateMode = "early_extension", Reason = "早期扩展：后台估计" };
        var model = new ScoreForecastSettingsUserControlModel((_, _, _) => fail
            ? throw new InvalidOperationException("offline") : Task.FromResult(result));
        await model.RefreshCommand.ExecuteAsync(null);
        Assert(!model.IsHistoricalRecord && model.CurrentPointText.Contains("当前") && model.TerminalPointText.StartsWith("预计终线")
            && model.ReasonText == result.Reason, "fresh network labels or early-extension reason duplicated");
        model.SelectedRecordIndex = -1;
        model.SelectedRecordIndex = 0;
        Assert(model.IsHistoricalRecord && model.CurrentPointText.Contains("当时报点")
            && model.TerminalPointText.StartsWith("当时预测终线") && !model.StatusText.Contains("预测已更新"),
            "history navigation retained fresh network labels/status");
        await model.RefreshCommand.ExecuteAsync(null);
        fail = true;
        await model.RefreshCommand.ExecuteAsync(null);
        Assert(model.HasResult && model.IsHistoricalRecord && model.RecordText.Contains("上次联网结果")
            && model.StatusText.Contains("offline"), "failed refresh mislabeled previous online result as current request");
        Assert(!model.ResearchModelHint.Contains("签发") && model.ResearchModelHint.Contains("无需按时打卡"),
            "research hint retained issuance jargon or check-in requirement");
    }

    private static async Task ChartProtocolAndSelectionAsync()
    {
        ScoreForecastResult Parse(JObject value, string id = "mashiro") => ScoreForecastClient.Parse(value.ToString(Formatting.None), 0, id, "bestdori");
        var legacy = Parsed();
        Assert(legacy.StartAt == 0 && legacy.Rows.All(row => row.History.Length == 0)
            && legacy.ChartNotice.Contains("未提供"), "legacy protocol must retain numbers without fabricating history");
        var valid = Parse(ResponseWithHistory());
        Assert(valid.StartAt > 0 && valid.ChartNotice == "" && valid.Rows.All(row => row.History.Length == 3), "valid histories not preserved");
        var badCases = new Action<JObject>[]
        {
            data => data.Remove("start_at"),
            data => data["start_at"] = "invalid",
            data => ((JObject)data["rows"]![1]!).Remove("history"),
            data => data["rows"]![1]!["history"] = JValue.CreateNull(),
            data => data["rows"]![1]!["history"] = new JArray(),
            data => data["rows"]![1]!["history"]![0] = new JArray(1),
            data => data["rows"]![1]!["history"]![0]![0] = 1,
            data => data["rows"]![1]!["history"]![0]![1] = -1,
            data => data["rows"]![1]!["history"]![0]![1] = 1.5,
            data => data["rows"]![1]!["history"]![1]![0] = data["rows"]![1]!["history"]![0]![0]!.DeepClone(),
            data => data["rows"]![1]!["history"]![2]![1] = 1,
            data => data["rows"]![1]!["history"]![2]![0] = data.Value<long>("issued_at") + 1
        };
        foreach (var change in badCases)
        {
            var data = ResponseWithHistory(); change(data);
            var rejected = Parse(data);
            Assert(rejected.Rows.Length == 4 && rejected.Rows.All(row => row.History.Length == 0)
                && rejected.StartAt == 0 && rejected.ChartNotice.Contains("曲线数据异常"),
                "partial or invalid curve must visibly degrade without losing numeric results");
        }
        var partial = Response(); partial["start_at"] = valid.StartAt;
        Assert(Parse(partial).ChartNotice.Contains("异常"), "new start without histories was silently treated as legacy");
        var correction = ResponseWithHistory();
        correction["rows"]![0]!["history"]![1]![1] = 5000000;
        Assert(Parse(correction).Rows[0].History[1].Ep == 5000000, "real historical score correction must remain visible");
        var early = ResponseWithHistory("r301"); early["end_at"] = early.Value<long>("issued_at") + 132 * 3600000L;
        Assert(Parse(early, "r301").Rows.Length == 4, "UI must allow backend-approved early R301");

        var calls = 0;
        var model = new ScoreForecastSettingsUserControlModel((_, _, _) => { calls++; return Task.FromResult(valid); });
        Assert(model.SelectedTierIndex == 2 && !model.HasChart, "chart must start on T1500 without data");
        await model.RefreshCommand.ExecuteAsync(null);
        Assert(model.HasChart && model.ChartRow?.Tier == 1500 && model.ReasonText == valid.Reason
            && model.CurrentPointText.Contains("3,000,000") && model.TerminalPointText.Contains("4,000,000"), "default chart labels/visible reason missing");
        for (var i = 0; i < 4; i++)
        {
            model.SelectedTierIndex = i;
            Assert(model.ChartRow?.Rank == model.ChartTiers[i] && model.CurrentPointText.Contains(valid.Rows[i].LastReportText)
                && model.TerminalPointText.Contains(ScoreForecastResult.BeijingTime(valid.EndAt)), "tier/time labels disagree with plot");
        }
        Assert(calls == 1, "chart tier selection must not fetch new forecasts");
        model.SelectedSourceIndex = 1;
        Assert(!model.HasChart && model.ChartRow == null && model.ReasonText == "" && model.CurrentPointText == "", "source change left stale chart or reason");

        var row = valid.Rows[2];
        var plot = new ScoreForecastPlot(row, valid.StartAt, valid.EndAt, 720, 280);
        Assert(Math.Abs(plot.X(valid.StartAt) - plot.Area.Left) < 0.001 && Math.Abs(plot.X(valid.EndAt) - plot.Area.Right) < 0.001,
            "time domain must include real activity start and prediction endpoint");
        var ratio = (plot.X(row.History[1].Time) - plot.X(row.History[0].Time)) / (plot.X(row.History[2].Time) - plot.X(row.History[0].Time));
        var actual = (row.History[1].Time - row.History[0].Time) / (double)(row.History[2].Time - row.History[0].Time);
        Assert(Math.Abs(ratio - actual) < 0.00001 && Math.Abs(ratio - 0.5) > 0.01, "history gaps were evenly spaced or filled");
        foreach (var hours in new[] { 3, 72, 168, 744 })
        foreach (var width in new[] { 0, 1, 41, 42, 64, 88, 105, 106, 260, 520, 1100 })
        {
            var scaled = new ScoreForecastPlot(row, valid.StartAt, valid.StartAt + hours * 3600000L, width, 280);
            Assert(scaled.TimeTicks.Length > 0 && scaled.TimeTicks.Length <= Math.Max(2, (int)(scaled.Area.Width / 100) + 1)
                && scaled.TimeTicks.All(time => time >= scaled.Start && time <= scaled.End)
                && scaled.Maximum >= row.Predicted, "adaptive axes overflowed long/short duration or narrow width");
            foreach (var time in scaled.TimeTicks)
            {
                var labelX = scaled.TimeLabelX(time, width);
                Assert(double.IsFinite(labelX) && labelX >= 0 && labelX <= Math.Max(0, width - 42),
                    "narrow chart time label must remain within a valid visible interval");
                if (width >= 106)
                    Assert(labelX == Math.Clamp(scaled.X(time) - 18, scaled.Area.Left, width - 42),
                        "normal-width time label positioning changed");
            }
        }
        Assert(ScoreForecastPlot.TickText(0) == "01-01\n08:00", "chart axis used host time zone");
        var zero = new ScoreForecastPlot(new ScoreForecastRow(1500, 0, 0, 1), 1, 2, 400, 280);
        Assert(double.IsFinite(zero.Y(0)) && zero.Maximum > 0, "zero EP made chart geometry invalid");
    }

    public static async Task ChildAsync(string mode)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (mode == "bad")
        {
            var stream = Console.OpenStandardOutput();
            await stream.WriteAsync(new byte[] { 0xff });
            await stream.FlushAsync();
            await Task.Delay(10000);
        }
        else if (mode == "wait")
        {
            var pidFile = Environment.GetEnvironmentVariable("MFA_FORECAST_TEST_PIDFILE");
            if (!string.IsNullOrEmpty(pidFile))
            {
                using var leaf = Process.Start(Child("leaf"))!;
                // 只在写入并关闭完成后发布凭据，避免测试端抢读尚未关闭的文件。
                await File.WriteAllLinesAsync(pidFile + ".part", [Environment.ProcessId.ToString(), leaf.Id.ToString()]);
                File.Move(pidFile + ".part", pidFile);
            }
            await Task.Delay(10000);
        }
        else if (mode == "leaf") await Task.Delay(10000);
        else Console.WriteLine(Response(mode is "r261" or "r301" ? mode : "mashiro").ToString(Formatting.None));
    }

    private static ProcessStartInfo Child(string mode)
    {
        var executable = Environment.ProcessPath!;
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false, true), StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(ScoreForecastTests).Assembly.Location);
        info.ArgumentList.Add("--score-forecast-child"); info.ArgumentList.Add(mode);
        return info;
    }

    private static async Task ProcessProtocolAsync()
    {
        Assert((await ScoreForecastClient.RunAsync(Child("ok"), "mashiro", "bestdori", TimeSpan.FromSeconds(15), default)).EventId == 331,
            "real pipe did not preserve Chinese JSON");
        foreach (var model in new[] { "r261", "r301" })
            Assert((await ScoreForecastClient.RunAsync(Child(model), model, "bestdori", TimeSpan.FromSeconds(15), default)).Model == model,
                "research model result did not survive real UTF-8 pipe");
        var watch = Stopwatch.StartNew();
        try { await ScoreForecastClient.RunAsync(Child("bad"), "mashiro", "bestdori", TimeSpan.FromSeconds(8), default); throw new Exception("bad UTF-8 accepted"); }
        catch (DecoderFallbackException) { }
        Assert(watch.Elapsed < TimeSpan.FromSeconds(5), "decoder failure waited for child exit instead of killing it");
        try { await ScoreForecastClient.RunAsync(Child("wait"), "mashiro", "bestdori", TimeSpan.FromMilliseconds(500), default); throw new Exception("timeout accepted"); }
        catch (TimeoutException) { }
        using var cancel = new CancellationTokenSource(500);
        try { await ScoreForecastClient.RunAsync(Child("wait"), "mashiro", "bestdori", TimeSpan.FromSeconds(8), cancel.Token); throw new Exception("cancel accepted"); }
        catch (OperationCanceledException) { }
        var directory = Path.GetFullPath(Path.Combine(".local", "score-forecast-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var pidFile = Path.Combine(directory, "children.txt");
        using var treeCancel = new CancellationTokenSource();
        Task<ScoreForecastResult>? pending = null;
        try
        {
            var info = Child("wait");
            info.Environment["MFA_FORECAST_TEST_PIDFILE"] = pidFile;
            pending = ScoreForecastClient.RunAsync(info, "mashiro", "bestdori", TimeSpan.FromSeconds(10), treeCancel.Token);
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(pidFile) && deadline.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            Assert(File.Exists(pidFile), "child process tree did not start");
            var pids = (await File.ReadAllLinesAsync(pidFile)).Select(int.Parse).ToArray();
            treeCancel.Cancel();
            try { await pending; throw new Exception("tree cancellation accepted"); }
            catch (OperationCanceledException) { }
            foreach (var pid in pids)
            {
                try { using var process = Process.GetProcessById(pid); Assert(process.HasExited || process.WaitForExit(3000), "cancel left a child or grandchild alive"); }
                catch (ArgumentException) { }
            }
        }
        finally
        {
            treeCancel.Cancel();
            if (pending != null) { try { await pending; } catch { } }
            if (File.Exists(pidFile)) File.Delete(pidFile);
            if (File.Exists(pidFile + ".part")) File.Delete(pidFile + ".part");
            Directory.Delete(directory);
        }
    }

    private static async Task PathResolutionAsync()
    {
        var directory = Path.GetFullPath(Path.Combine(".local", "预测 空格-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var script = Path.Combine(directory, "score_forecast.py");
        await File.WriteAllTextAsync(script, "");
        try
        {
            var config = new JObject { ["child_exec"] = "python.exe", ["child_args"] = new JArray("-X", "utf8", Path.Combine(directory, "profile_manager.py")) };
            foreach (var model in new[] { "mashiro", "rui", "nanami", "r261", "r301" })
            foreach (var source in new[] { "bestdori", "hhwx" })
            {
                var info = ScoreForecastClient.CreateStartInfo(config, Environment.CurrentDirectory, model, source);
                Assert(info.ArgumentList.SequenceEqual(new[] { "-X", "utf8", script, "--model", model, "--source", source }),
                    "Python arguments corrupted a Chinese/spaced path or source/model selection");
                Assert(info.Environment["PYTHONIOENCODING"] == "utf-8" && !info.UseShellExecute && info.CreateNoWindow,
                    "Python pipe encoding or hidden direct startup missing");
            }
        }
        finally { File.Delete(script); Directory.Delete(directory); }
    }
}
