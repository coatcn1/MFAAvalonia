using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MFAAvalonia.Helper;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MFAAvalonia.Helper;

public static class IconHelper
{
    public const string DefaultBrandIconUri =
        "avares://MFAAvalonia.Core/Assets/maabangdream-icon.png";
    public const string DefaultBrandWindowIconUri =
        "avares://MFAAvalonia.Core/Assets/logo.ico";

    private static readonly Lazy<Bitmap> LazyIcon = new(LoadIconWithFallback);
    private static readonly Lazy<WindowIcon> LazyWindowIcon = new(LoadWindowIcon);
    private static bool _usesDefaultBrandIcon;
    private static string? _selectedIconPath;
    public static Bitmap Icon => LazyIcon.Value;
    public static WindowIcon WindowIcon => LazyWindowIcon.Value;

    private static WindowIcon LoadWindowIcon()
    {
        var icon = Icon;
        if (OperatingSystem.IsWindows() && (_usesDefaultBrandIcon
            || string.Equals(Path.GetExtension(_selectedIconPath), ".ico", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                // Win32 按 DPI 从 ICO 选取小图，避免将完整大 PNG 直接缩成任务栏图标。
                using var stream = _usesDefaultBrandIcon
                    ? AssetLoader.Open(new Uri(DefaultBrandWindowIconUri))
                    : File.OpenRead(_selectedIconPath!);
                return new WindowIcon(stream);
            }
            catch (Exception ex)
            {
                LoggerHelper.Warning($"多尺寸窗口图标加载失败，回退品牌图片：{ex.Message}");
            }
        }
        // 用户图标及非 Windows 平台沿用原有位图路径和优先级。
        return new WindowIcon(icon);
    }

    private static Bitmap LoadIconWithFallback()
    {
        try
        {
            var dataDirectory = AppPaths.DataRoot;
            var installDirectory = AppPaths.InstallRoot;

            // 尝试从 interface.json 同目录读取 icon 字段
            var interfacePath = AppPaths.InterfaceJsonPath;
            if (File.Exists(interfacePath))
            {
                var interfaceIcon = TryGetInterfaceIcon(interfacePath);
                if (!string.IsNullOrWhiteSpace(interfaceIcon))
                {
                    var interfaceIconPath = Path.Combine(dataDirectory, interfaceIcon);
                    if (File.Exists(interfaceIconPath))
                    {
                        using var fileStream = File.OpenRead(interfaceIconPath);
                        _selectedIconPath = interfaceIconPath;
                        return new Bitmap(fileStream);
                    }
                }
            }

            // 尝试从执行目录加载
            var iconPath = Path.Combine(installDirectory, "Assets", "logo.ico");
            if (!File.Exists(iconPath))
                iconPath = Path.Combine(installDirectory, "assets", "logo.ico");
            if (File.Exists(iconPath))
            {
                using var fileStream = File.OpenRead(iconPath);
                _selectedIconPath = iconPath;
                return new Bitmap(fileStream);
            }

            // 标题栏复用完整 ICO 的 64 像素帧，避免原图强缩小产生噪点；外部图标仍优先。
            var uri = new Uri(DefaultBrandIconUri);
            if (AssetLoader.Exists(uri))
            {
                using var assets = AssetLoader.Open(uri);
                _usesDefaultBrandIcon = true;
                return new Bitmap(assets);
            }

            LoggerHelper.Warning("未找到内嵌图标资源");
            return CreateEmptyImage();
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"图标加载失败: {ex}");
            return CreateEmptyImage();
        }
    }

    private static string? TryGetInterfaceIcon(string interfacePath)
    {
        try
        {
            var json = JsonHelper.LoadJson<JObject>(interfacePath, null);
            return json?["icon"]?.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap CreateEmptyImage()
    {
        // 创建 1x1 透明位图
        var size = new PixelSize(1, 1);
        var dpi = new Vector(96, 96);
        var format = PixelFormat.Rgba8888;

        var writeableBitmap = new WriteableBitmap(size, dpi, format);

        using var buffer = writeableBitmap.Lock();

        var pixels = new byte[buffer.Size.Width * buffer.Size.Height * 4];

        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0; // R
            pixels[i + 1] = 0; // G
            pixels[i + 2] = 0; // B
            pixels[i + 3] = 0; // A
        }

        Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);


        return writeableBitmap;
    }
}
