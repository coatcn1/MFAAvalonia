using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using System.Globalization;
using MFAAvalonia.Helper.Converters;
using MFAAvalonia.Configuration;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using MFAAvalonia.ViewModels.Windows;
using Newtonsoft.Json;

static class DevelopmentUpdateTests
{
    private static void Assert(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "development-update-tests", Guid.NewGuid().ToString("N"));
        var axaml = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "MFAAvalonia", "Views", "UserControls", "Settings", "VersionUpdateSettingsUserControl.axaml"));
        CheckViewContract(axaml);
        var rootView = XDocument.Load(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(axaml)!, "..", "..", "Windows", "RootView.axaml")));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var label = rootView.Descendants().Single(node => (string?)node.Attribute(x + "Name") == "DevelopmentBuildLabel");
        Assert(label.Name.LocalName == "TextBlock" && (string?)label.Attribute("Text") == "开发版"
            && (string?)label.Attribute("IsVisible") == "{x:Static helper:DevelopmentUpdatePolicy.IsDevelopmentBuild}"
            && label.Attribute("Margin") == null, "development title label missing or leaving portable spacing");
        try
        {
            CheckMetadataParsing(Path.Combine(root, "metadata-parsing"));
            foreach (var mode in new[] { "marker", "interrupted", "portable" })
            {
                var install = Path.Combine(root, mode);
                var working = Path.Combine(root, mode + "-working");
                Directory.CreateDirectory(install);
                Directory.CreateDirectory(working);
                // 独立程序目录使启动身份与真实用户配置隔离，工作目录故意与安装目录不同。
                foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.TopDirectoryOnly)
                             .Where(file => Path.GetExtension(file) is ".dll" or ".exe" or ".json"))
                    File.Copy(file, Path.Combine(install, Path.GetFileName(file)));
                if (mode == "marker")
                    File.WriteAllText(Path.Combine(install, DevelopmentUpdatePolicy.MarkerFileName), "malformed deployment marker");
                else if (mode == "interrupted")
                    Directory.CreateDirectory(Path.Combine(install, ".maabangdream-backup", "deployment"));
                else
                    File.WriteAllText(Path.Combine(working, DevelopmentUpdatePolicy.MarkerFileName), "working directory is irrelevant");
                if (mode != "interrupted")
                    WriteMetadata(install, "3b4b494", true);

                var executable = Path.Combine(install, "MFAAvalonia.AutoSaveTests.exe");
                var info = new ProcessStartInfo(executable)
                {
                    WorkingDirectory = working, UseShellExecute = false, CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                if (!OperatingSystem.IsWindows())
                {
                    info.FileName = "dotnet";
                    info.ArgumentList.Add(Path.Combine(install, "MFAAvalonia.AutoSaveTests.dll"));
                }
                foreach (var argument in new[] { "--development-update-child", mode })
                    info.ArgumentList.Add(argument);
                using var child = Process.Start(info) ?? throw new InvalidOperationException("update test child did not start");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
                var error = child.StandardError.ReadToEndAsync(timeout.Token);
                try
                {
                    await child.WaitForExitAsync(timeout.Token);
                    Assert(child.ExitCode == 0, $"update isolation {mode}: {await error}; {await output}");
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                        await child.WaitForExitAsync();
                    }
                }
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("Development update isolation tests passed (marker, interrupted deployment, portable controls, direct/queued entry points, source identity display and settings preservation)");
    }

    public static async Task ChildAsync(string mode)
    {
        var development = mode != "portable";
        Assert(DevelopmentUpdatePolicy.IsDevelopmentBuild == development
            && DevelopmentUpdatePolicy.AllowsPortableUpdates != development, "wrong startup installation identity");
        var build = DevelopmentBuildInfo.Current;
        var expectedDisplay = !development ? "1.5.5" : mode == "marker" ? "3b4b494 · 有本地修改" : "开发版";
        Assert(DevelopmentBuildInfo.GetResourceDisplayVersion("1.5.5") == expectedDisplay,
            "source metadata must replace only development display versions");
        Assert(!development ? build.Commit.Length == 0 : mode == "marker"
                ? build.SynchronizationText.Contains("2026-12-27 14:00:00 +08:00") : build.SynchronizationText.Contains("未知"),
            "development sync timestamp or portable metadata isolation changed");
        WriteMetadata(AppContext.BaseDirectory, "abcdef0", false);
        Assert(ReferenceEquals(build, DevelopmentBuildInfo.Current)
            && DevelopmentBuildInfo.GetResourceDisplayVersion("1.5.5") == expectedDisplay, "startup build metadata was reread");
        var source = Path.Combine(AppContext.BaseDirectory, "payload");
        var target = Path.Combine(AppContext.BaseDirectory, "target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(source, "payload.txt"), "new package");
        File.WriteAllText(Path.Combine(target, "payload.txt"), "original");
        var originalFiles = Directory.GetFileSystemEntries(AppContext.BaseDirectory).Order().ToArray();
        var queue = typeof(VersionChecker).GetField("Queue", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var count = queue.GetType().GetProperty("Count")!;

        if (development)
        {
            // 不初始化配置或 UI 就直调所有入口；任何漏网分支都会留下副作用或抛错。
            VersionChecker.Check();
            VersionChecker.CheckCDKAsync();
            VersionChecker.CheckMFAVersionAsync();
            VersionChecker.CheckResourceVersionAsync();
            VersionChecker.UpdateResourceAsync();
            VersionChecker.UpdateResourceAsync("v0.0.0");
            VersionChecker.UpdateResourceFromLocalPackageAsync("missing-package.zip");
            VersionChecker.UpdateMFAAsync();
            VersionChecker.UpdateMaaFwAsync();
            VersionChecker.CheckForCDK(false);
            foreach (var github in new[] { true, false })
            {
                await VersionChecker.CheckForResourceUpdatesAsync(github);
                await VersionChecker.CheckForMFAUpdatesAsync(github);
                await VersionChecker.UpdateResource(github, action: () => throw new Exception("update callback ran"));
                await VersionChecker.UpdateMFA(github);
            }
            await VersionChecker.UpdateResource(false, localPackagePath: "missing-package.zip");
            await VersionChecker.UpdateMaaFw();
            await VersionChecker.CopyAndDelete(source, target);
            await VersionChecker.CopyUpdatePayload(source, installTargetRootOverride: target);
            Assert((int)count.GetValue(queue)! == 0, "development check enqueued work");
            Assert(originalFiles.SequenceEqual(Directory.GetFileSystemEntries(AppContext.BaseDirectory).Order()),
                "blocked entry initialized config, logs or update files");
            Assert(File.ReadAllText(Path.Combine(target, "payload.txt")) == "original", "blocked update overwrote files");
        }
        else
        {
            // 无开发凭据的便携对照仍走真实复制路径，且保留原有空参数早退。
            await VersionChecker.CopyAndDelete("", "");
            await VersionChecker.CopyAndDelete(null!, null!);
            await VersionChecker.CopyUpdatePayload(source, installTargetRootOverride: target);
            Assert(File.ReadAllText(Path.Combine(target, "payload.txt")) == "new package", "portable copying was disabled");
        }

        using var handler = new CountingHandler();
        using var client = new HttpClient(handler);
        try
        {
            var result = await VersionChecker.GetLatestVersionAndDownloadUrlFromGithubAsync("owner", "repo",
                httpClient: client, versionTypeOverride: VersionChecker.VersionType.Stable, webFallbackHttpClient: client);
            Assert(development && result == ("", "", ""), "development release query returned a release");
        }
        catch (InvalidOperationException) when (!development && handler.Requests > 0) { }
        Assert(development ? handler.Requests == 0 : handler.Requests > 0, "release query ignored installation policy");

        Assert(DevelopmentUpdatePolicy.IsProtectedUpdateTarget(Path.Combine(AppContext.BaseDirectory, "libs", "missing.dll")) == development,
            "nested updater target escaped protection");
        if (development && mode == "marker")
        {
            File.Delete(Path.Combine(AppContext.BaseDirectory, DevelopmentUpdatePolicy.MarkerFileName));
            Assert(DevelopmentUpdatePolicy.IsDevelopmentBuild, "startup protection changed after marker removal");
        }

        ConfigurationManager.Current.SetConfig(new Dictionary<string, object>
        {
            [ConfigurationKeys.EnableCheckVersion] = true,
            [ConfigurationKeys.EnableAutoUpdateResource] = true,
            [ConfigurationKeys.EnableAutoUpdateMFA] = true,
            [ConfigurationKeys.DownloadSourceIndex] = 0,
            [ConfigurationKeys.ProxyAddress] = "127.0.0.1:8000",
            ["Debug"] = true,
        });
        var saved = JsonConvert.SerializeObject(ConfigurationManager.Current.Config);
        var model = new VersionUpdateSettingsUserControlModel();
        model.ResourceVersion = "1.5.5";
        model.RefreshDebugActionsVisibility();
        Assert(model.IsDevelopmentBuild == development && model.AllowsPortableUpdates != development
            && model.ShowLocalPackageUpdate != development, "wrong development settings visibility");
        Assert(model.EnableCheckVersion && model.EnableAutoUpdateResource && model.EnableAutoUpdateMFA,
            "development policy overwrote saved update choices");
        Assert(model.ProxyAddress == "127.0.0.1:8000" && model.DevelopmentUpdateMessage.Contains("开发脚本"),
            "proxy or development guidance missing");
        Assert(model.ResourceVersion == "1.5.5" && model.ResourceDisplayVersion == expectedDisplay
            && model.MfaVersion == RootViewModel.Version, "display identity changed protocol or MFA versions");
        var rootModel = new RootViewModel();
        rootModel.ShowResourceVersion("1.5.5");
        Assert(rootModel.ResourceVersion == (!development ? "v1.5.5" : mode == "marker" ? expectedDisplay : string.Empty),
            "title resource slot added a v prefix, old version or duplicate development label");
        var title = new TitleConverter().Convert(["", false, "MFA", RootViewModel.Version, "MaaBanGDream", rootModel.ResourceVersion, true],
            typeof(string), null, CultureInfo.InvariantCulture)?.ToString() ?? "";
        Assert(development ? !title.Contains("1.5.5") && title.Split("开发版").Length == 2 : title.Contains("v1.5.5") && !title.Contains("开发版"),
            "window title mixed release and development identities");
        if (development)
        {
            await model.UpdateResourceFromLocalPackageCommand.ExecuteAsync(null);
            model.QueryCdkTimeCommand.Execute(null);
        }
        Assert(saved == JsonConvert.SerializeObject(ConfigurationManager.Current.Config), "opening settings rewrote configuration");
    }

    private static void CheckViewContract(string axaml)
    {
        var document = XDocument.Load(axaml);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => document.Descendants().Single(node => (string?)node.Attribute(x + "Name") == name);
        foreach (var name in new[] { "PortableUpdateSourceSettings", "PortableUpdateTogglesCard", "PortableUpdateActionsCard" })
            Assert((string?)Named(name).Attribute("IsVisible") == "{Binding AllowsPortableUpdates}", "unprotected settings block: " + name);
        Assert((string?)Named("DevelopmentUpdateCard").Attribute("IsVisible") == "{Binding IsDevelopmentBuild}", "development identity missing");
        Assert(document.Descendants().Any(node => (string?)node.Attribute("Text") == "{Binding ResourceDisplayVersion}")
            && Named("DevelopmentUpdateCard").Descendants().Any(node => (string?)node.Attribute("Text") == "{Binding DevelopmentSynchronizationText}"),
            "settings still bind raw release version or omit sync timestamp");
        foreach (var name in new[] { "SharedProxySettings", "InstalledVersionsCard" })
            Assert(Named(name).AncestorsAndSelf().All(node => node.Attribute("IsVisible") == null), "shared information hidden: " + name);
        foreach (var button in document.Descendants().Where(node => node.Name.LocalName == "Button"
                     && ((string?)node.Attribute("Command"))?.StartsWith("{Binding ", StringComparison.Ordinal) == true))
            Assert(button.Ancestors().Any(node => (string?)node.Attribute("IsVisible") is "{Binding AllowsPortableUpdates}" or "{Binding ShowLocalPackageUpdate}"),
                "update action escaped protected settings blocks");
    }

    private static void WriteMetadata(string root, string commit, bool? dirty) =>
        File.WriteAllText(Path.Combine(root, "profile-manager.json"), JsonConvert.SerializeObject(new
        {
            development_build = new { commit, dirty, synced_at = "2026-12-27T14:00:00.1234567+08:00" }
        }));

    private static void CheckMetadataParsing(string root)
    {
        Directory.CreateDirectory(root);
        Assert(DevelopmentBuildInfo.Read(root).DisplayVersion == "开发版", "missing metadata did not fall back safely");
        WriteMetadata(root, "3b4b494", false);
        Assert(DevelopmentBuildInfo.Read(root).DisplayVersion == "3b4b494", "clean checkout mislabeled as dirty");
        File.WriteAllText(Path.Combine(root, "profile-manager.json"), JsonConvert.SerializeObject(new
        {
            development_build = new { commit = "3b4b494", dirty = false, synced_at = DateTimeOffset.Parse("2026-12-27T14:00:00+08:00", CultureInfo.InvariantCulture) }
        }));
        Assert(DevelopmentBuildInfo.Read(root).SynchronizationText.Contains("2026-12-27 14:00:00 +08:00"),
            "Json.NET ISO date serialization lost the original offset");
        WriteMetadata(root, "3b4b494", true);
        Assert(DevelopmentBuildInfo.Read(root).DisplayVersion == "3b4b494 · 有本地修改", "dirty checkout lost its warning");
        WriteMetadata(root, "", null);
        Assert(DevelopmentBuildInfo.Read(root).DisplayVersion == "开发版"
            && !DevelopmentBuildInfo.Read(root).SynchronizationText.Contains("未知"), "no-git metadata must retain synchronization time");
        foreach (var json in new[] { "not json", "[]", "{}", "{\"development_build\":{\"commit\":\"1.5.5\",\"dirty\":true,\"synced_at\":\"2026-12-27T14:00:00+08:00\"}}",
                     "{\"development_build\":{\"commit\":\"3b4b494\",\"dirty\":\"true\",\"synced_at\":\"2026-12-27T14:00:00+08:00\"}}",
                     "{\"development_build\":{\"commit\":\"3b4b494\",\"dirty\":false,\"synced_at\":\"2026-12-27T14:00:00\"}}" })
        {
            File.WriteAllText(Path.Combine(root, "profile-manager.json"), json);
            Assert(DevelopmentBuildInfo.Read(root).DisplayVersion == "开发版", "malformed metadata escaped safe display fallback");
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        }
    }
}
