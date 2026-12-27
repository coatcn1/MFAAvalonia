using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MFAAvalonia.Helper;

public sealed record DevelopmentBuildInfo(string Commit, bool? Dirty, DateTimeOffset? SyncedAt)
{
    // 只消费开发脚本的部署快照；不读取工作目录，不让界面刷新重新访问磁盘。
    public static DevelopmentBuildInfo Current { get; } = DevelopmentUpdatePolicy.IsDevelopmentBuild
        ? Read(AppContext.BaseDirectory)
        : new(string.Empty, null, null);

    public string RevisionText => string.IsNullOrEmpty(Commit) ? string.Empty
        : Commit + (Dirty == true ? " · 有本地修改" : Dirty is null ? " · 修改状态未知" : string.Empty);
    public string DisplayVersion => string.IsNullOrEmpty(RevisionText) ? "开发版" : RevisionText;
    public string BuildLabel => string.IsNullOrEmpty(RevisionText) ? "开发版" : $"开发版 {RevisionText}";
    public string SynchronizationText => SyncedAt is { } syncedAt
        ? $"同步时间：{syncedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)}"
        : "同步时间：未知（请通过开发脚本同步）";

    public static string GetResourceDisplayVersion(string resourceVersion) =>
        DevelopmentUpdatePolicy.IsDevelopmentBuild ? Current.DisplayVersion : resourceVersion;

    internal static DevelopmentBuildInfo Read(string installRoot)
    {
        var fallback = new DevelopmentBuildInfo(string.Empty, null, null);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(installRoot, "profile-manager.json")));
            if (!document.RootElement.TryGetProperty("development_build", out var build)
                || build.ValueKind != JsonValueKind.Object
                || !build.TryGetProperty("commit", out var commitValue) || commitValue.ValueKind != JsonValueKind.String
                || !build.TryGetProperty("dirty", out var dirtyValue)
                || dirtyValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)
                || !build.TryGetProperty("synced_at", out var syncedValue) || syncedValue.ValueKind != JsonValueKind.String)
                return fallback;

            var commit = commitValue.GetString() ?? string.Empty;
            var syncedText = syncedValue.GetString() ?? string.Empty;
            if ((commit.Length > 0 && !Regex.IsMatch(commit, "\\A[0-9a-fA-F]{7,40}\\z", RegexOptions.CultureInvariant))
                || !Regex.IsMatch(syncedText, "(?:Z|[+-][0-9]{2}:[0-9]{2})\\z", RegexOptions.CultureInvariant)
                || !DateTimeOffset.TryParse(syncedText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var syncedAt))
                return fallback;

            return new DevelopmentBuildInfo(commit.ToLowerInvariant(), dirtyValue.ValueKind == JsonValueKind.Null ? null : dirtyValue.GetBoolean(), syncedAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            // 旧 sidecar、部署中断或坏元数据仅降级显示，不影响启动及原始版本语义。
            return fallback;
        }
    }
}
