// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.App.ViewModels;

public sealed record MappingApplicationScope(string Label, ApplicationButtonProfile? Profile);

public partial class MappingViewModel
{
    // Replaced as a whole (not Clear/Add) so the ComboBox TwoWay SelectedItem
    // binding never observes an empty intermediate collection.
    [ObservableProperty]
    private ObservableCollection<MappingApplicationScope> _applicationScopes = new();

    [ObservableProperty]
    private ObservableCollection<InstalledApplication> _availableApplications = new();

    private bool _applicationsLoaded;

    /// <summary>
    /// 第一次打开按键映射页时，把「已安装应用」下拉框填起来。
    /// 只在页面真正显示时调用，绝不在视图模型构造里调 —— 枚举要扫 AppX 清单、
    /// 注册表、开始菜单和正在运行的进程。
    ///
    /// 枚举本身要几百毫秒，所以丢到后台线程做：页面先出来，下拉框随后自己填满。
    /// 以前是在页面加载事件里同步跑，第一次点「按键映射」会明显定格一下。
    /// </summary>
    public void EnsureApplicationsLoaded()
    {
        if (_applicationsLoaded) return;
        _applicationsLoaded = true;

        string? previous = SelectedInstalledApplication?.ExecutablePath;
        string? previousCustom = SelectedCustomApplicationCandidate?.ExecutablePath;

        _ = Task.Run(() =>
        {
            try
            {
                var items = BuildApplicationItems(forceRefresh: false);
                RunOnUiThread(() => ApplyAvailableApplications(items, previous, previousCustom));
            }
            catch (Exception ex)
            {
                // 填不上就填不上，界面上还有「浏览…」可选，不能因为这个把页面搞崩。
                AppLogger.Warn($"读取已安装应用列表失败：{ex.Message}", "MappingViewModel");
            }
        });
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    [ObservableProperty]
    private MappingApplicationScope? _selectedApplicationScope;

    [ObservableProperty]
    private InstalledApplication? _selectedInstalledApplication;

    [ObservableProperty]
    private InstalledApplication? _selectedCustomApplicationCandidate;

    public void RefreshAvailableApplications(bool forceRefresh = false)
    {
        string? previous = SelectedInstalledApplication?.ExecutablePath;
        string? previousCustom = SelectedCustomApplicationCandidate?.ExecutablePath;

        // 先把整张表建好，再一次性换上去：几百条逐个 Add 会触发几百次集合变更通知。
        var items = BuildApplicationItems(forceRefresh);
        ApplyAvailableApplications(items, previous, previousCustom);
    }

    private static List<InstalledApplication> BuildApplicationItems(bool forceRefresh)
    {
        var items = new List<InstalledApplication>
        {
            new("选择已安装应用…", string.Empty, string.Empty)
        };
        items.AddRange(InstalledApplicationCatalog.GetInstalledApplications(forceRefresh));
        return items;
    }

    private void ApplyAvailableApplications(List<InstalledApplication> items, string? previous, string? previousCustom)
    {
        AvailableApplications = new ObservableCollection<InstalledApplication>(items);

        SelectedInstalledApplication = AvailableApplications.FirstOrDefault(app =>
            !string.IsNullOrEmpty(previous) && string.Equals(app.ExecutablePath, previous, StringComparison.OrdinalIgnoreCase))
            ?? AvailableApplications[0];
        SelectedCustomApplicationCandidate = AvailableApplications.FirstOrDefault(app =>
            !string.IsNullOrEmpty(previousCustom) && string.Equals(app.ExecutablePath, previousCustom, StringComparison.OrdinalIgnoreCase))
            ?? AvailableApplications[0];
    }

    [RelayCommand]
    public void AddSelectedApplication()
    {
        if (SelectedInstalledApplication is { ExecutablePath: { Length: > 0 } path } app)
            AddApplicationMapping(path, app.PackageFamilyName);
    }

    [RelayCommand]
    public void AddSelectedCustomApplication()
    {
        if (SelectedCustomApplicationCandidate is { ExecutablePath: { Length: > 0 } path } application)
            AddCustomApplication(path, application.ApplicationUserModelId, application.DisplayName);
    }

    [RelayCommand]
    public void RefreshApplications() => RefreshAvailableApplications(forceRefresh: true);

    private bool _refreshingApplicationScopes;
    private ApplicationButtonProfile? ActiveApplicationProfile => SelectedApplicationScope?.Profile;
    public bool IsApplicationMapping => ActiveApplicationProfile != null;

    internal bool DiffersFromDefaultMapping(RemoteButton button, ButtonTrigger trigger)
    {
        if (SelectedDevice is not { } device || ActiveApplicationProfile is not { } profile) return false;

        var inherited = device.Mappings?.FirstOrDefault(mapping => mapping.Button == button)
            ?? new ButtonMapping { Button = button };
        var resolved = profile.Resolve(inherited);
        var action = resolved.GetEffectiveAction(trigger);
        var baseAction = inherited.GetEffectiveAction(trigger);
        return !action.Equals(baseAction) ||
            (action.Action == ButtonAction.RepeatSingleClick &&
             !resolved.GetEffectiveAction(ButtonTrigger.SingleClick).Equals(inherited.GetEffectiveAction(ButtonTrigger.SingleClick)));
    }
    public string RestoreEditingActionLabel => IsApplicationMapping ? "继承通用动作" : "恢复此项默认";
    public string? ApplicationMappingPath => ActiveApplicationProfile?.ExecutablePath;

    public string? ApplicationMappingIdentity => ActiveApplicationProfile is not { } profile
        ? null
        : string.IsNullOrEmpty(profile.PackageFamilyName)
            ? profile.ExecutablePath
            : $"{profile.ExecutablePath}\nPackageFamilyName: {profile.PackageFamilyName}";
    partial void OnSelectedApplicationScopeChanged(MappingApplicationScope? value)
    {
        if (!_refreshingApplicationScopes)
        {
            CloseEditor();
            NotifyApplicationScopeChanged();
            LoadMappings();
        }
    }

    private void NotifyApplicationScopeChanged()
    {
        OnPropertyChanged(nameof(IsApplicationMapping));
        OnPropertyChanged(nameof(ApplicationMappingPath));
        OnPropertyChanged(nameof(ApplicationMappingIdentity));
        OnPropertyChanged(nameof(RestoreEditingActionLabel));
        OnPropertyChanged(nameof(CanRestoreEditingDefault));
    }

    private void RefreshApplicationScopes(ApplicationButtonProfile? selected = null)
    {
        _refreshingApplicationScopes = true;
        try
        {
            var scopes = new List<MappingApplicationScope>
            {
                new("所有应用（通用）", null)
            };
            foreach (var profile in SelectedDevice?.ApplicationButtonProfiles ?? [])
            {
                string name = Path.GetFileNameWithoutExtension(profile.ExecutablePath);
                scopes.Add(new(name, profile));
            }

            ApplicationScopes = new ObservableCollection<MappingApplicationScope>(scopes);
            SelectedApplicationScope = ApplicationScopes.FirstOrDefault(scope => ReferenceEquals(scope.Profile, selected))
                ?? ApplicationScopes[0];
        }
        finally
        {
            _refreshingApplicationScopes = false;
        }
        NotifyApplicationScopeChanged();
    }

    public void AddApplicationMapping(string executablePath, string? packageFamilyName = null)
    {
        if (SelectedDevice is not { } device) return;

        // A packaged app's exe lives under WindowsApps, which a standard user
        // cannot stat; File.Exists would silently reject a perfectly valid
        // selection. Rely on the .exe extension and the catalog/PFN instead.
        string? pathError = ApplicationPathPolicy.Validate(executablePath, packageFamilyName);
        if (pathError != null)
        {
            ActionFeedback.ReportFailure("添加应用映射", pathError);
            return;
        }

        string path = Path.GetFullPath(executablePath.Trim());
        string? familyName = packageFamilyName ?? InstalledApplicationCatalog.TryGetPackageFamilyName(path);
        AppLogger.Info(
            $"Adding app mapping: exe={path}, pfn={familyName ?? "<none>"}, suppliedPfn={packageFamilyName ?? "<none>"}",
            "KeyMapping");

        var profile = device.ApplicationButtonProfiles
            .FirstOrDefault(candidate => candidate.Matches(path, familyName));
        if (profile == null)
        {
            profile = new ApplicationButtonProfile { ExecutablePath = path, PackageFamilyName = familyName };
            var added = profile;
            _config.Update(_ => device.ApplicationButtonProfiles = [.. device.ApplicationButtonProfiles, added]);
        }
        else if (string.IsNullOrEmpty(profile.PackageFamilyName) && !string.IsNullOrEmpty(familyName))
        {
            // Upgrade an existing path-based profile (or one created by manual browse).
            _config.Update(_ => profile.PackageFamilyName = familyName);
        }

        CloseEditor();
        RefreshApplicationScopes(profile);
        LoadMappings();
    }

    public void RemoveApplicationMapping()
    {
        if (SelectedDevice is not { } device || ActiveApplicationProfile is not { } profile) return;
        _config.Update(_ => device.ApplicationButtonProfiles = device.ApplicationButtonProfiles
            .Where(candidate => !ReferenceEquals(candidate, profile)).ToList());
        CloseEditor();
        RefreshApplicationScopes();
        LoadMappings();
    }

    private void SaveApplicationMapping(RemoteDevice device, ApplicationButtonProfile profile, ButtonMapping edited)
    {
        if (!_config.Current.Devices.Contains(device) || !device.ApplicationButtonProfiles.Contains(profile)) return;
        var inherited = device.ResolveButtonMapping(edited.Button, null) ?? new ButtonMapping { Button = edited.Button };
        _config.Update(_ => profile.SaveButton(inherited, edited));
        if (!ReferenceEquals(SelectedDevice, device) || !ReferenceEquals(ActiveApplicationProfile, profile)) return;
        MappingRevision++;
        OnPropertyChanged(nameof(MappingRevision));
        OnPropertyChanged(nameof(CanRestoreEditingDefault));
        CanvasStateChanged?.Invoke();
    }
}
