using Avalonia.Collections;
using Avalonia.Styling;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions;
using MFAAvalonia.Extensions.MaaFW;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Other;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Linq;
using System.IO;
using System.Windows.Input;

namespace MFAAvalonia.ViewModels.Pages;

public partial class SettingsViewModel : ViewModelBase
{
    // 演出设置和谱面更新必须共用完整 runtime_options 的唯一保存所有者。
    public MFAAvalonia.ViewModels.UsersControls.Settings.PerformanceProfileSettingsUserControlModel PerformanceSettings { get; } = new();
    public MFAAvalonia.ViewModels.UsersControls.Settings.ScoreForecastSettingsUserControlModel ScoreForecast { get; } = new();
    private bool _hotkeysInitialized;
    private bool _syncingCurrentConfiguration;

    protected override void Initialize()
    {
        _hotKeyShowGui = MFAHotKey.Parse(GlobalConfiguration.GetValue(ConfigurationKeys.ShowGui, ""));
        _hotKeyLinkStart = MFAHotKey.Parse(GlobalConfiguration.GetValue(ConfigurationKeys.LinkStart, ""));

        DispatcherHelper.PostOnMainThread(InitializeHotkeysAfterStartup);
    }

    private void InitializeHotkeysAfterStartup()
    {
        if (_hotkeysInitialized)
        {
            return;
        }

        _hotkeysInitialized = true;

        SetHotKey(ref _hotKeyShowGui, _hotKeyShowGui, ConfigurationKeys.ShowGui,
            Instances.RootViewModel.ToggleVisibleCommand, LangKeys.HotKeyShowGui);

        SetHotKey(ref _hotKeyLinkStart, _hotKeyLinkStart, ConfigurationKeys.LinkStart,
            new RelayCommand(() => Instances.InstanceTabBarViewModel.ActiveTab?.TaskQueueViewModel?.ToggleCommand.Execute(null)),
            LangKeys.HotKeyLinkStart);
    }

    #region 多开实例管理

    /// <summary>
    /// 多开实例列表（用于设置界面的配置管理）
    /// </summary>
    public ObservableCollection<InstanceTabViewModel> ConfigurationList => Instances.InstanceTabBarViewModel.Tabs;
    public ObservableCollection<InstanceTabViewModel> FilteredConfigurationList { get; } = new();

    [ObservableProperty] private InstanceTabViewModel? _currentConfiguration;
    [ObservableProperty] private bool _isConfigurationPopupOpen;
    [ObservableProperty] private string _configurationSearchText = string.Empty;

    public SettingsViewModel()
    {
        var tabVm = Instances.InstanceTabBarViewModel;
        tabVm.PropertyChanged += OnInstanceTabBarViewModelPropertyChanged;
        tabVm.Tabs.CollectionChanged += OnConfigurationListCollectionChanged;

        ApplyInterfaceMetadata(MaaProcessor.Interface);
        // SettingsViewModel 可能晚于 interface 创建；主动补读外部说明文件。
        _ = MaaProcessor.RefreshSettingsMetadataAsync(this);
        RefreshCurrentConfiguration();
        RefreshFilteredConfigurationList();
    }

    public void ApplyInterfaceMetadata(MaaInterface? maaInterface)
    {
        if (maaInterface == null)
        {
            ShowResourceIssues = false;
            ResourceGithub = string.Empty;
            ResourceIssues = string.Empty;
            ResourceDescription = string.Empty;
            ResourceContact = string.Empty;
            ResourceLicense = string.Empty;
            ResourceProjectName = string.Empty;
            ResourceProjectIdentifier = string.Empty;
            ResourceProjectVersion = string.Empty;
            HasResourceProjectIdentifier = false;
            HasResourceProjectVersion = false;
            ClearResourceIcon();
            HasResourceProjectInfo = false;
            HasResourceDescription = false;
            HasResourceContact = false;
            HasResourceLicense = false;
            return;
        }

        ShowResourceIssues = !string.IsNullOrWhiteSpace(maaInterface.Url) || !string.IsNullOrWhiteSpace(maaInterface.Github);
        ResourceGithub = (!string.IsNullOrWhiteSpace(maaInterface.Github) ? maaInterface.Github : maaInterface.Url) ?? string.Empty;
        ResourceIssues = string.IsNullOrWhiteSpace(ResourceGithub)
            ? string.Empty
            : $"{ResourceGithub}/issues";
        var resourceName = LanguageHelper.GetLocalizedString(maaInterface.Name ?? maaInterface.Label ?? string.Empty);
        var resourceIdentifier = LanguageHelper.GetLocalizedString(maaInterface.Label ?? string.Empty);
        ResourceProjectName = resourceName;
        ResourceProjectIdentifier = resourceIdentifier.Equals(resourceName, StringComparison.Ordinal) ? string.Empty : resourceIdentifier;
        ResourceProjectVersion = DevelopmentBuildInfo.GetResourceDisplayVersion(LanguageHelper.GetLocalizedString(maaInterface.Version ?? string.Empty));
        HasResourceProjectIdentifier = !string.IsNullOrWhiteSpace(ResourceProjectIdentifier);
        HasResourceProjectVersion = !string.IsNullOrWhiteSpace(ResourceProjectVersion);
        // 先清空上一份资源的异步内容，避免加载期间把旧项目说明误显示为当前项目说明。
        ApplyResolvedInterfaceContent(string.Empty, string.Empty, string.Empty);
        LoadResourceIcon(maaInterface.AboutIcon ?? maaInterface.Icon);
        HasResourceProjectInfo = !string.IsNullOrWhiteSpace(ResourceProjectName)
                                 || !string.IsNullOrWhiteSpace(ResourceProjectIdentifier)
                                 || !string.IsNullOrWhiteSpace(ResourceProjectVersion)
                                 || HasResourceIcon;
    }

    public void ApplyResolvedInterfaceContent(string description, string contact, string license)
    {
        ResourceDescription = description;
        ResourceContact = contact;
        ResourceLicense = license;
        HasResourceDescription = !string.IsNullOrWhiteSpace(description);
        HasResourceContact = !string.IsNullOrWhiteSpace(contact);
        HasResourceLicense = !string.IsNullOrWhiteSpace(license);
    }

    private void LoadResourceIcon(string? icon)
    {
        Bitmap? bitmap = null;
        try
        {
            var source = LanguageHelper.GetLocalizedString(icon ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(source)
                && (!Uri.TryCreate(source, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                var path = source.Contains("{PROJECT_DIR}", StringComparison.Ordinal)
                    ? MaaInterface.ReplacePlaceholder(source, AppPaths.DataRoot)
                    : Path.IsPathRooted(source) ? source : Path.Combine(AppPaths.DataRoot, source);
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    bitmap = new Bitmap(path);
            }
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"加载项目图标失败：原因={ex.Message}");
        }

        var previous = ResourceIcon;
        ResourceIcon = bitmap;
        HasResourceIcon = bitmap is not null;
        previous?.Dispose();
    }

    private void ClearResourceIcon()
    {
        var previous = ResourceIcon;
        ResourceIcon = null;
        HasResourceIcon = false;
        previous?.Dispose();
    }

    partial void OnCurrentConfigurationChanged(InstanceTabViewModel? value)
    {
        if (value != null && !_syncingCurrentConfiguration)
        {
            Instances.InstanceTabBarViewModel.ActiveTab = value;
        }

        IsConfigurationPopupOpen = false;
    }

    public void RefreshCurrentConfiguration()
    {
        _syncingCurrentConfiguration = true;
        try
        {
            CurrentConfiguration = Instances.InstanceTabBarViewModel.ActiveTab
                                   ?? ConfigurationList.FirstOrDefault();
        }
        finally
        {
            _syncingCurrentConfiguration = false;
        }
    }

    partial void OnConfigurationSearchTextChanged(string value)
    {
        RefreshFilteredConfigurationList();
    }

    [RelayCommand]
    private void ToggleConfigurationPopup()
    {
        IsConfigurationPopupOpen = !IsConfigurationPopupOpen;
        if (IsConfigurationPopupOpen)
        {
            RefreshFilteredConfigurationList();
        }
    }

    [RelayCommand]
    private void SelectConfiguration(InstanceTabViewModel? configuration)
    {
        if (configuration == null) return;
        CurrentConfiguration = configuration;
    }

    [ObservableProperty] private string _newConfigurationName = string.Empty;

    [RelayCommand]
    private void AddConfiguration()
    {
        // 如果用户输入了名称，检查是否已存在
        if (!string.IsNullOrWhiteSpace(NewConfigurationName))
        {
            var configExists = ConfigurationList.Any(tab =>
                tab.Name.Equals(NewConfigurationName, System.StringComparison.OrdinalIgnoreCase));
            
            if (configExists)
            {
                ToastHelper.Error(LangKeys.ConfigNameAlreadyExists.ToLocalizationFormatted(false, NewConfigurationName));
                return;
            }
        }
        
        // 添加新的多开实例
        Instances.InstanceTabBarViewModel.AddInstanceCommand.Execute(null);
        
        // 如果用户输入了名称，则设置实例名称
        if (!string.IsNullOrWhiteSpace(NewConfigurationName))
        {
            var newTab = Instances.InstanceTabBarViewModel.ActiveTab;
            if (newTab != null)
            {
                MaaProcessorManager.Instance.SetInstanceName(newTab.InstanceId, NewConfigurationName);
                newTab.UpdateName();
            }
            NewConfigurationName = string.Empty;
        }
        
        ToastHelper.Success(LangKeys.ConfigAddedSuccessfully.ToLocalizationFormatted(false,
            Instances.InstanceTabBarViewModel.ActiveTab?.Name ?? ""));
    }

    #endregion 多开实例管理

    private void OnInstanceTabBarViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstanceTabBarViewModel.ActiveTab))
        {
            RefreshCurrentConfiguration();
        }
    }

    private void OnConfigurationListCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshFilteredConfigurationList();
        RefreshCurrentConfiguration();
    }

    private void RefreshFilteredConfigurationList()
    {
        FilteredConfigurationList.Clear();
        var query = ConfigurationSearchText?.Trim() ?? string.Empty;
        foreach (var item in ConfigurationList)
        {
            if (string.IsNullOrEmpty(query)
                || item.Name.Contains(query, System.StringComparison.OrdinalIgnoreCase))
            {
                FilteredConfigurationList.Add(item);
            }
        }
    }

    #region HotKey
    [ObservableProperty] private bool _enableHotKey = true;
    private MFAHotKey _hotKeyShowGui = MFAHotKey.NOTSET;

    public MFAHotKey HotKeyShowGui
    {
        get => _hotKeyShowGui;
        set => SetHotKey(ref _hotKeyShowGui, value, ConfigurationKeys.ShowGui, Instances.RootViewModel.ToggleVisibleCommand,
            LangKeys.HotKeyShowGui);
    }

    private MFAHotKey _hotKeyLinkStart = MFAHotKey.NOTSET;

    public MFAHotKey HotKeyLinkStart
    {
        get => _hotKeyLinkStart;
        set => SetHotKey(ref _hotKeyLinkStart, value, ConfigurationKeys.LinkStart,
            new RelayCommand(() => Instances.InstanceTabBarViewModel.ActiveTab?.TaskQueueViewModel?.ToggleCommand.Execute(null)),
            LangKeys.HotKeyLinkStart);
    }

    public void SetHotKey(ref MFAHotKey value, MFAHotKey? newValue, string type, ICommand command, string ownerResourceKey)
    {
        if (newValue != null)
        {
            if (!GlobalHotkeyService.Register(newValue.Gesture, command, ownerResourceKey, out var occupiedBy))
            {
                newValue = new MFAHotKey(true)
                {
                    ResourceKey = "HotKeyOccupiedBy",
                    ResourceArgsKeys = [occupiedBy ?? "UnknownItem"]
                };
            }
            GlobalConfiguration.SetValue(type, newValue.ToString());
            SetProperty(ref value, newValue);
        }
    }

    #endregion HotKey
    
    #region 资源

    [ObservableProperty] private bool _showResourceIssues;
    [ObservableProperty] private string _resourceIssues = string.Empty;
    [ObservableProperty] private string _resourceGithub = string.Empty;

    [ObservableProperty] private string _resourceContact = string.Empty;
    [ObservableProperty] private string _resourceDescription = string.Empty;
    [ObservableProperty] private string _resourceLicense = string.Empty;
    [ObservableProperty] private string _resourceProjectName = string.Empty;
    [ObservableProperty] private string _resourceProjectIdentifier = string.Empty;
    [ObservableProperty] private string _resourceProjectVersion = string.Empty;
    [ObservableProperty] private Bitmap? _resourceIcon;
    [ObservableProperty] private bool _hasResourceIcon;
    [ObservableProperty] private bool _hasResourceProjectInfo;
    [ObservableProperty] private bool _hasResourceProjectIdentifier;
    [ObservableProperty] private bool _hasResourceProjectVersion;
    [ObservableProperty] private bool _hasResourceContact;
    [ObservableProperty] private bool _hasResourceDescription;
    [ObservableProperty] private bool _hasResourceLicense;

    #endregion
}
