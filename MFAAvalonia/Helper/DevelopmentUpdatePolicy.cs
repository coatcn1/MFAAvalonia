using System;
using System.IO;

namespace MFAAvalonia.Helper;

public static class DevelopmentUpdatePolicy
{
    public const string MarkerFileName = ".maabangdream-mfa-stop-status.json";
    public const string DevelopmentMessage = "开发版由开发脚本同步，不检查或安装便携版更新。";

    // 使用程序目录的持久部署凭据，直接双击启动也生效，不依赖版本号或用户配置。
    public static bool IsDevelopmentBuild { get; } = IsProtectedInstallation(AppContext.BaseDirectory);
    public static bool AllowsPortableUpdates => !IsDevelopmentBuild;

    public static bool IsProtectedInstallation(string installRoot) =>
        File.Exists(Path.Combine(installRoot, MarkerFileName))
        // 部署脚本先备份再删除旧标记；中断部署仍须保留保护。
        || Directory.Exists(Path.Combine(installRoot, ".maabangdream-backup", "deployment"));

    public static bool IsProtectedUpdateTarget(string targetPath)
    {
        // 旧更新器入口也接受文件或子目录目标，须沿祖先查找安装根的保护凭据。
        for (var directory = new DirectoryInfo(Path.GetFullPath(targetPath)); directory != null; directory = directory.Parent)
        {
            if (IsProtectedInstallation(directory.FullName))
                return true;
        }
        return false;
    }
}
