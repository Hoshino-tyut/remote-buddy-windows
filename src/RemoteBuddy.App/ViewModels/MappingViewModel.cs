// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Config;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Platform.Windows.Input;

namespace RemoteBuddy.App.ViewModels;

public sealed class CategoryFilterItemViewModel
{
    public ButtonActionCategory Category { get; init; }
    public string Title { get; init; } = string.Empty;
    public bool IsSelected { get; init; }
}

public sealed class ActionOptionViewModel
{
    public ButtonAction Action { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public IconKind Glyph { get; init; }
    public string? ShortcutBadge { get; init; }
    public bool HasShortcutBadge => !string.IsNullOrEmpty(ShortcutBadge);
    public bool IsSelected { get; init; }
    public bool IsAvailable { get; init; } = true;
}

public sealed class CustomApplicationItemViewModel
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public bool IsSelected { get; init; }
}

public partial class MappingGestureViewModel : ObservableObject
{
    private readonly ButtonMapping _mapping;
    private readonly ButtonTrigger _trigger;
    private readonly Action? _onModified;
    private ConfiguredButtonAction _configured;

    public ConfiguredButtonAction Configured => _configured;

    public ButtonAction Action
    {
        get => _configured.Action;
        set
        {
            if (_configured.Action == value) return;
            _configured.Action = value;
            Commit();
        }
    }

    public string Shortcut
    {
        get => _configured.Shortcut ?? string.Empty;
        set
        {
            string normalized = value?.Trim() ?? string.Empty;
            if (ButtonActionCatalog.UsesShortcut(Action) && !string.IsNullOrEmpty(normalized) &&
                !NativeInputSender.TryParseShortcut(normalized, out _, out _))
            {
                ShortcutValidationError = $"看不懂「{normalized}」这个快捷键。写成 Ctrl+C、Alt+Tab、F11 这种样子。";
                return;
            }
            ShortcutValidationError = string.Empty;
            _configured.Shortcut = string.IsNullOrEmpty(normalized) ? null : normalized;
            Commit();
        }
    }

    public string Text
    {
        get => _configured.Text ?? string.Empty;
        set
        {
            _configured.Text = string.IsNullOrEmpty(value) ? null : value;
            Commit();
        }
    }

    public string Url
    {
        get => _configured.Url ?? string.Empty;
        set
        {
            _configured.Url = CustomActionUrlPolicy.NormalizedInput(value);
            Commit();
        }
    }

    public string? ApplicationProfileId
    {
        get => _configured.ApplicationProfileId;
        set
        {
            _configured.ApplicationProfileId = string.IsNullOrWhiteSpace(value) ? null : value;
            Commit();
        }
    }

    private string _shortcutValidationError = string.Empty;
    public string ShortcutValidationError
    {
        get => _shortcutValidationError;
        private set
        {
            if (SetProperty(ref _shortcutValidationError, value))
            {
                OnPropertyChanged(nameof(HasShortcutError));
            }
        }
    }

    public bool HasShortcutError => !string.IsNullOrEmpty(ShortcutValidationError);

    public bool ShowRepeatNeedsClickWarning =>
        _trigger == ButtonTrigger.LongPress &&
        Action == ButtonAction.RepeatSingleClick &&
        !HasConfiguredSingleClick();

    public bool IsConfigured => _configured.Action switch
    {
        ButtonAction.Disabled => false,
        ButtonAction.CustomShortcut or ButtonAction.TemporaryVoiceShortcut => !string.IsNullOrWhiteSpace(_configured.Shortcut),
        ButtonAction.OpenUrl => !string.IsNullOrWhiteSpace(_configured.Url),
        ButtonAction.OpenCustomApplication => !string.IsNullOrWhiteSpace(_configured.ApplicationProfileId),
        ButtonAction.TextSnippet => !string.IsNullOrWhiteSpace(_configured.Text),
        _ => true
    };

    public string DisplaySummary => ButtonActionCatalog.FormatActionSummary(
        _mapping.Button,
        _trigger,
        _configured,
        _mapping.GetConfiguredAction(ButtonTrigger.SingleClick));

    public MappingGestureViewModel(ButtonMapping mapping, ButtonTrigger trigger, Action? onModified)
    {
        _mapping = mapping;
        _trigger = trigger;
        _onModified = onModified;
        _configured = mapping.GetConfiguredAction(trigger).Clone();
    }

    public void SetConfigured(ConfiguredButtonAction configured)
    {
        ShortcutValidationError = string.Empty;
        _configured = configured.Clone();
        Commit();
    }

    public void Clear()
    {
        ShortcutValidationError = string.Empty;
        _configured = ConfiguredButtonAction.Disabled;
        Commit();
    }

    internal void NotifyRepeatDependencyChanged() => OnPropertyChanged(nameof(ShowRepeatNeedsClickWarning));

    private bool HasConfiguredSingleClick()
    {
        var single = _mapping.GetConfiguredAction(ButtonTrigger.SingleClick);
        return ButtonActionCatalog.CanRepeatOnHold(single.Action);
    }

    private void Commit()
    {
        _mapping.SetConfiguredAction(_trigger, _configured);
        OnPropertyChanged(nameof(Action));
        OnPropertyChanged(nameof(Shortcut));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Url));
        OnPropertyChanged(nameof(ApplicationProfileId));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(DisplaySummary));
        OnPropertyChanged(nameof(ShowRepeatNeedsClickWarning));
        _onModified?.Invoke();
    }
}

public partial class MappingItemViewModel : ObservableObject
{
    public ButtonMapping Source { get; }
    public RemoteButton Button => Source.Button;
    public string ButtonName => GetButtonDisplayName(Button);

    private bool _isPressed;

    /// <summary>
    /// 这个键此刻正被按住。用户按遥控器时卡片点亮，一眼就知道自己按的是哪个键。
    /// </summary>
    public bool IsPressed
    {
        get => _isPressed;
        set => SetProperty(ref _isPressed, value);
    }

    /// <summary>
    /// 卡片标题行的小图标。按键本身有专属形状的用专属图标，其余归到分类图标上。
    /// </summary>
    public IconKind Glyph => Button switch
    {
        RemoteButton.Power => IconKind.Power,
        RemoteButton.Up => IconKind.ArrowUp,
        RemoteButton.Down => IconKind.ArrowDown,
        RemoteButton.Left => IconKind.ArrowLeft,
        RemoteButton.Right => IconKind.ArrowRight,
        RemoteButton.Ok => IconKind.Check,
        RemoteButton.Back => IconKind.ArrowLeft,
        RemoteButton.Home => IconKind.Home,
        RemoteButton.Menu => IconKind.Menu,
        RemoteButton.VolumeUp => IconKind.Volume,
        RemoteButton.VolumeDown => IconKind.VolumeLow,
        RemoteButton.Mute => IconKind.Mute,
        RemoteButton.LiveTv => IconKind.Tv,
        RemoteButton.YouTube => IconKind.Play,
        RemoteButton.Netflix => IconKind.Play,
        RemoteButton.Input => IconKind.Unplug,
        RemoteButton.Voice => IconKind.Microphone,
        _ => IconKind.Star
    };

    public MappingGestureViewModel SingleClick { get; }
    public MappingGestureViewModel DoubleClick { get; }
    public MappingGestureViewModel LongPress { get; }

    public string SingleClickSummary => SingleClick.DisplaySummary;
    public string DoubleClickSummary => DoubleClick.DisplaySummary;
    public string LongPressSummary => LongPress.DisplaySummary;

    public MappingItemViewModel(ButtonMapping source, Action? onModified = null)
    {
        Source = source;
        void WrapModified()
        {
            OnPropertyChanged(nameof(SingleClickSummary));
            OnPropertyChanged(nameof(DoubleClickSummary));
            OnPropertyChanged(nameof(LongPressSummary));
            LongPress?.NotifyRepeatDependencyChanged();
            onModified?.Invoke();
        }
        SingleClick = new MappingGestureViewModel(source, ButtonTrigger.SingleClick, WrapModified);
        DoubleClick = new MappingGestureViewModel(source, ButtonTrigger.DoubleClick, WrapModified);
        LongPress = new MappingGestureViewModel(source, ButtonTrigger.LongPress, WrapModified);
    }

    public MappingGestureViewModel GetGesture(ButtonTrigger trigger) => trigger switch
    {
        ButtonTrigger.SingleClick => SingleClick,
        ButtonTrigger.DoubleClick => DoubleClick,
        ButtonTrigger.LongPress => LongPress,
        _ => throw new ArgumentOutOfRangeException(nameof(trigger))
    };

    public void Clear()
    {
        SingleClick.Clear();
        DoubleClick.Clear();
        LongPress.Clear();
    }

    public static string GetButtonDisplayName(RemoteButton button) => button switch
    {
        RemoteButton.Power => "电源键",
        RemoteButton.Voice => "语音键",
        RemoteButton.Up => "上键",
        RemoteButton.Down => "下键",
        RemoteButton.Left => "左键",
        RemoteButton.Right => "右键",
        RemoteButton.Ok => "确定键",
        RemoteButton.Back => "返回键",
        RemoteButton.Home => "主页键",
        RemoteButton.Menu => "菜单键",
        RemoteButton.VolumeUp => "音量 +",
        RemoteButton.VolumeDown => "音量 −",
        RemoteButton.LiveTv => "TV 键",
        RemoteButton.Mute => "静音键",
        RemoteButton.PlayPause => "播放 / 暂停",
        RemoteButton.YouTube => "YouTube 键",
        RemoteButton.Netflix => "Netflix 键",
        RemoteButton.Input => "信源键",
        RemoteButton.Custom => "自定义键",
        _ => button.ToString()
    };
}

public partial class MappingViewModel : ObservableObject
{
    private readonly ConfigService _config;
    private readonly Action<WizardMode>? _openWizard;
    private readonly Action<string>? _navigate;
    private readonly Dictionary<string, List<MappingItemViewModel>> _drafts = new();
    private readonly HashSet<RemoteButton> _activeButtons = new();
    private IReadOnlySet<PresetApplication>? _installedAppsOverride;

    public int MappingRevision { get; private set; }

    [ObservableProperty]
    private ObservableCollection<MappingItemViewModel> _currentMappings = new();

    public ObservableCollection<RemoteDevice> Devices { get; } = new();
    public bool HasDevices => Devices.Count > 0;

    [ObservableProperty]
    private RemoteDevice? _selectedDevice;

    [ObservableProperty]
    private MappingItemViewModel? _selectedMapping;

    private bool _isVoiceActive;
    public bool IsVoiceActive
    {
        get => _isVoiceActive;
        set
        {
            if (SetProperty(ref _isVoiceActive, value))
            {
                CanvasStateChanged?.Invoke();
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorOpen))]
    [NotifyPropertyChangedFor(nameof(EditingButtonDisplayName))]
    [NotifyPropertyChangedFor(nameof(CanRestoreEditingDefault))]
    private RemoteButton? _editingButton;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditorOpen))]
    [NotifyPropertyChangedFor(nameof(EditingTriggerDisplayName))]
    [NotifyPropertyChangedFor(nameof(CanRestoreEditingDefault))]
    private ButtonTrigger? _editingTrigger;

    [ObservableProperty]
    private ButtonActionCategory _selectedCategory = ButtonActionCategory.BasicKeys;

    [ObservableProperty]
    private string _customShortcutInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShortcutError))]
    private string _shortcutValidationError = string.Empty;

    [ObservableProperty]
    private string _urlInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUrlTestFeedback))]
    private string _urlTestFeedback = string.Empty;

    [ObservableProperty]
    private bool _isUrlTestSuccess;

    [ObservableProperty]
    private string _snippetInput = string.Empty;

    [ObservableProperty]
    private string _customAppFocusShortcutInput = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCustomAppShortcutError))]
    private string _customAppShortcutError = string.Empty;

    public ObservableCollection<CategoryFilterItemViewModel> VisibleCategories { get; } = new();
    public ObservableCollection<ActionOptionViewModel> VisibleActionOptions { get; } = new();
    public ObservableCollection<CustomApplicationItemViewModel> CustomApplications { get; } = new();

    // The common-phrase category is laid out as two groups instead of the plain action grid.
    public ActionOptionViewModel? PhraseOpenOption =>
        VisibleActionOptions.FirstOrDefault(option => option.Action == ButtonAction.OpenCommonPhrases);
    public ActionOptionViewModel? PhraseSnippetOption =>
        VisibleActionOptions.FirstOrDefault(option => option.Action == ButtonAction.TextSnippet);
    public bool HasPhraseOpenOption => PhraseOpenOption != null;
    public bool HasPhraseSnippetOption => PhraseSnippetOption != null;

    public IReadOnlySet<RemoteButton> ActiveButtons => _activeButtons;

    internal event Action<RemoteButton>? HardwareButtonPressed;
    internal event Action? CanvasStateChanged;
    internal event Action<ButtonAction, string?>? RequestOpenShortcutPicker;
    internal event Action? RequestScrollEditorIntoView;

    public bool IsEditorOpen => EditingButton.HasValue && EditingTrigger.HasValue;
    public bool HasShortcutError => !string.IsNullOrEmpty(ShortcutValidationError);
    public bool HasCustomAppShortcutError => !string.IsNullOrEmpty(CustomAppShortcutError);
    public bool HasUrlTestFeedback => !string.IsNullOrEmpty(UrlTestFeedback);
    public bool IsNativeKeyboardLocked => false;
    public bool CanRestoreEditingDefault =>
        !IsNativeKeyboardLocked && EditingButton is { } button && EditingTrigger is { } trigger &&
        (ActiveApplicationProfile is { } profile
            ? profile.OverridesTrigger(button, trigger)
            : trigger is ButtonTrigger.SingleClick or ButtonTrigger.LongPress);
    public bool CanClearEditingAction => !IsNativeKeyboardLocked;

    public string EditingButtonDisplayName => EditingButton is { } b ? MappingItemViewModel.GetButtonDisplayName(b) : string.Empty;
    public string EditingTriggerDisplayName => EditingTrigger switch
    {
        ButtonTrigger.SingleClick => "单击",
        ButtonTrigger.DoubleClick => "双击",
        ButtonTrigger.LongPress => "长按",
        _ => string.Empty
    };

    public ConfiguredButtonAction EditingConfiguredAction =>
        GetEditingGesture()?.Configured ?? ConfiguredButtonAction.Disabled;

    public bool IsEditingDisabled => !IsNativeKeyboardLocked && EditingConfiguredAction.Action == ButtonAction.Disabled;

    public bool IsDirectPassthroughLockActive =>
        !IsNativeKeyboardLocked &&
        EditingButton is { } btn &&
        EditingTrigger is { } trig &&
        trig != ButtonTrigger.SingleClick &&
        GetConfiguredAction(btn, ButtonTrigger.SingleClick).Action == ButtonAction.DirectPassthrough;

    public bool ShowLongPressHoldRepeatOption =>
        EditingTrigger == ButtonTrigger.LongPress && !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked;

    public bool IsHoldRepeatSelected => EditingConfiguredAction.Action == ButtonAction.RepeatSingleClick;

    public bool ShowRepeatNeedsClickWarning =>
        IsHoldRepeatSelected &&
        EditingButton is { } btn &&
        !ButtonActionCatalog.CanRepeatOnHold(GetConfiguredAction(btn, ButtonTrigger.SingleClick).Action);

    public bool ShowCategoryGrid => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked;
    public int ActionGridColumns => SelectedCategory == ButtonActionCategory.DirectPassthrough ? 1 : 3;
    public bool ShowDirectPassthroughHelp => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked && SelectedCategory == ButtonActionCategory.DirectPassthrough;
    public string DirectPassthroughHelpText => ButtonActionCatalog.GetDirectPassthroughHelpText(EditingButton, SelectedDevice?.ModelType);
    public string DirectPassthroughActiveNote => ButtonActionCatalog.GetDirectPassthroughActiveNote(EditingButton, SelectedDevice?.ModelType);
    public bool ShowGenericActionGrid => ShowCategoryGrid && SelectedCategory != ButtonActionCategory.CommonPhrases;
    public bool ShowPhraseActionRow => ShowCategoryGrid && SelectedCategory == ButtonActionCategory.CommonPhrases;
    public bool ShowCustomShortcutEditor => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked && SelectedCategory == ButtonActionCategory.Custom && ButtonActionCatalog.UsesShortcut(EditingConfiguredAction.Action);
    public bool ShowTemporaryVoiceShortcutHelp => false;
    public bool TemporaryVoiceShortcutMatchesDefault => false;
    public bool ShowOpenUrlEditor => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked && SelectedCategory == ButtonActionCategory.Custom && EditingConfiguredAction.Action == ButtonAction.OpenUrl;
    public bool ShowTextSnippetEditor => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked && SelectedCategory == ButtonActionCategory.CommonPhrases && EditingConfiguredAction.Action == ButtonAction.TextSnippet;
    public bool ShowCustomApplicationEditor => !IsDirectPassthroughLockActive && !IsNativeKeyboardLocked && SelectedCategory == ButtonActionCategory.Applications && EditingConfiguredAction.Action == ButtonAction.OpenCustomApplication;

    public string CustomShortcutDisplay =>
        string.IsNullOrWhiteSpace(EditingConfiguredAction.Shortcut) ? "还没设置" : EditingConfiguredAction.Shortcut!;

    public bool HasCustomShortcutValue => !string.IsNullOrWhiteSpace(EditingConfiguredAction.Shortcut);

    public bool HasUrlInput => !string.IsNullOrWhiteSpace(UrlInput);
    public bool IsUrlValid => CustomActionUrlPolicy.TryValidateUrl(UrlInput, out _);
    public bool ShowInvalidUrlHint => HasUrlInput && !IsUrlValid;

    public CustomApplicationProfile? SelectedCustomApplication =>
        EditingConfiguredAction.ApplicationProfileId is { } id
            ? _config.Current.CustomApplications.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal))
            : null;

    public bool HasSelectedCustomApplication => SelectedCustomApplication != null;
    public bool IsCustomAppNoneStrategy => SelectedCustomApplication?.FocusStrategy == CustomApplicationFocusStrategy.None;
    public bool IsCustomAppShortcutStrategy => SelectedCustomApplication?.FocusStrategy == CustomApplicationFocusStrategy.KeyboardShortcut;
    public bool HasCustomAppFocusShortcut => !string.IsNullOrWhiteSpace(SelectedCustomApplication?.FocusShortcut);

    public string TriggerTimingHint => EditingTrigger switch
    {
        ButtonTrigger.DoubleClick when EditingConfiguredAction.Action != ButtonAction.Disabled =>
            "设了双击之后，单击会先等 0.3 秒，看是不是双击。",
        ButtonTrigger.LongPress when EditingConfiguredAction.Action is not (ButtonAction.Disabled or ButtonAction.RepeatSingleClick) =>
            "设了长按之后，按住 0.55 秒触发长按动作；短按的话，松手时触发单击。",
        ButtonTrigger.SingleClick => "按下就触发。如果同一个键还设了双击或长按，会先判断是哪种按法。",
        _ => string.Empty
    };

    public bool IsTriggerTimingWarning =>
        (EditingTrigger == ButtonTrigger.DoubleClick && EditingConfiguredAction.Action != ButtonAction.Disabled) ||
        (EditingTrigger == ButtonTrigger.LongPress && EditingConfiguredAction.Action is not (ButtonAction.Disabled or ButtonAction.RepeatSingleClick));

    public bool HasTriggerTimingHint => !string.IsNullOrEmpty(TriggerTimingHint);

    public bool IsG9N9N => SelectedDevice?.ModelType == RemoteModelType.GoogleG9N9N;

    public string DeviceNote => SelectedDevice == null
        ? "先连上遥控器，才能设置按键。"
        : string.Empty;

    public MappingViewModel(ConfigService config) : this(config, null, null)
    {
    }

    public MappingViewModel(ConfigService config, Action<WizardMode>? openWizard, Action<string>? navigate = null)
    {
        _config = config;
        _openWizard = openWizard;
        _navigate = navigate;
        SyncDevicesCollection();
        _selectedDevice = Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId);
        // Application enumeration is deferred until the mapping page is first
        // shown (EnsureApplicationsLoaded). Doing it here would block startup:
        // PackageManager + manifest XML + registry + Process.GetProcesses().
        RefreshApplicationScopes();
        LoadMappings();
    }

    internal void SetInstalledApplicationsForTest(IReadOnlySet<PresetApplication>? installedApps)
    {
        _installedAppsOverride = installedApps;
        RefreshEditorCollections();
    }

    private bool _isSyncingDevices;
    private bool _isSyncingSubEditorInputs;

    [RelayCommand]
    public void AddDevice() => _openWizard?.Invoke(WizardMode.DeviceOnly);

    [RelayCommand]
    public void OpenCommonPhrases() => _navigate?.Invoke("CommonPhrases");

    partial void OnSelectedDeviceChanged(RemoteDevice? value)
    {
        ClearPressedState();
        EditingButton = null;
        EditingTrigger = null;
        RefreshApplicationScopes();
        OnPropertyChanged(nameof(DeviceNote));
        OnPropertyChanged(nameof(IsG9N9N));
        if (!_isSyncingDevices)
        {
            LoadMappings();
        }
    }

    partial void OnCustomShortcutInputChanged(string value)
    {
        if (_isSyncingSubEditorInputs || !ButtonActionCatalog.UsesShortcut(EditingConfiguredAction.Action)) return;
        string trimmed = value?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmed) && !NativeInputSender.TryParseShortcut(trimmed, out _, out _))
        {
            ShortcutValidationError = $"看不懂「{trimmed}」这个快捷键。写成 Ctrl+C、Alt+Tab、F11 这种样子。";
            return;
        }
        ShortcutValidationError = string.Empty;
        if (GetEditingGesture() is { } gesture)
        {
            var next = gesture.Configured.Clone();
            next.Shortcut = string.IsNullOrEmpty(trimmed) ? null : trimmed;
            gesture.SetConfigured(next);
            NotifyEditorProperties();
        }
    }

    partial void OnUrlInputChanged(string value)
    {
        if (_isSyncingSubEditorInputs) return;
        UrlTestFeedback = string.Empty;
        if (GetEditingGesture() is { } gesture && gesture.Action == ButtonAction.OpenUrl)
        {
            var next = gesture.Configured.Clone();
            next.Url = CustomActionUrlPolicy.NormalizedInput(value);
            gesture.SetConfigured(next);
        }
        OnPropertyChanged(nameof(HasUrlInput));
        OnPropertyChanged(nameof(IsUrlValid));
        OnPropertyChanged(nameof(ShowInvalidUrlHint));
    }

    partial void OnSnippetInputChanged(string value)
    {
        if (_isSyncingSubEditorInputs) return;
        if (GetEditingGesture() is { } gesture && gesture.Action == ButtonAction.TextSnippet)
        {
            var next = gesture.Configured.Clone();
            next.Text = string.IsNullOrEmpty(value) ? null : value;
            gesture.SetConfigured(next);
        }
    }

    partial void OnCustomAppFocusShortcutInputChanged(string value)
    {
        if (_isSyncingSubEditorInputs || SelectedCustomApplication is not { } profile) return;
        string trimmed = value?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(trimmed) && !NativeInputSender.TryParseShortcut(trimmed, out _, out _))
        {
            CustomAppShortcutError = $"看不懂「{trimmed}」这个快捷键。";
            return;
        }
        CustomAppShortcutError = string.Empty;
        SetCustomAppFocusShortcut(string.IsNullOrEmpty(trimmed) ? null : trimmed);
    }

    [RelayCommand]
    public void SelectButton(string buttonName)
    {
        if (Enum.TryParse<RemoteButton>(buttonName, out var btn))
        {
            var match = CurrentMappings.FirstOrDefault(m => m.Button == btn);
            if (match != null)
            {
                SelectedMapping = match;
                CanvasStateChanged?.Invoke();
            }
        }
    }

    public void SelectButton(RemoteButton button)
    {
        var match = CurrentMappings.FirstOrDefault(m => m.Button == button);
        if (match != null)
        {
            SelectedMapping = match;
            CanvasStateChanged?.Invoke();
        }
    }

    public void BeginEdit(RemoteButton button, ButtonTrigger trigger)
    {
        SelectButton(button);
        EditingButton = button;
        EditingTrigger = trigger;

        var configured = GetConfiguredAction(button, trigger);
        var visibleFilters = ButtonActionCatalog.GetVisibleCategories(button, trigger);
        var category = ButtonActionCatalog.GetCategory(configured.Action);
        if (configured.Action is ButtonAction.Disabled or ButtonAction.RepeatSingleClick)
        {
            SelectedCategory = ButtonActionCategory.BasicKeys;
        }
        else if (visibleFilters.Contains(category))
        {
            SelectedCategory = category;
        }
        else
        {
            SelectedCategory = ButtonActionCategory.BasicKeys;
        }

        SyncSubEditorInputs(configured);
        RefreshEditorCollections();
        NotifyEditorProperties();
        RequestScrollEditorIntoView?.Invoke();
    }

    [RelayCommand]
    public void CloseEditor()
    {
        EditingButton = null;
        EditingTrigger = null;
        ShortcutValidationError = string.Empty;
        UrlTestFeedback = string.Empty;
        NotifyEditorProperties();
        CanvasStateChanged?.Invoke();
    }

    [RelayCommand]
    public void SelectCategory(ButtonActionCategory category)
    {
        if (SelectedCategory == category) return;
        SelectedCategory = category;
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void SelectAction(ButtonAction action)
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return;

        if (ButtonActionCatalog.UsesShortcut(action))
        {
            if (gesture.Action == action && !string.IsNullOrWhiteSpace(gesture.Configured.Shortcut))
            {
                return;
            }
            RequestOpenShortcutPicker?.Invoke(action, null);
            return;
        }

        var updated = gesture.Configured.Clone();
        updated.Action = action;
        gesture.SetConfigured(updated);
        SyncSubEditorInputs(updated);
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void SelectHoldRepeat()
    {
        if (IsNativeKeyboardLocked || EditingTrigger != ButtonTrigger.LongPress) return;
        SelectAction(ButtonAction.RepeatSingleClick);
    }

    [RelayCommand]
    public void RestoreDefaultAction()
    {
        if (IsNativeKeyboardLocked || EditingButton is not { } btn || EditingTrigger is not { } trig || SelectedDevice == null) return;
        if (trig == ButtonTrigger.DoubleClick && !IsApplicationMapping) return;
        if (GetEditingGesture() is not { } gesture) return;

        var def = IsApplicationMapping
            ? SelectedDevice.ResolveButtonMapping(btn, null)?.GetConfiguredAction(trig) ?? ConfiguredButtonAction.Disabled
            : RemoteDevice.GetDefaultAction(SelectedDevice.ModelType, btn, trig);
        gesture.SetConfigured(def);
        var visibleFilters = ButtonActionCatalog.GetVisibleCategories(btn, trig);
        var targetCat = ButtonActionCatalog.GetCategory(def.Action);
        SelectedCategory = def.Action is ButtonAction.Disabled or ButtonAction.RepeatSingleClick
            ? ButtonActionCategory.BasicKeys
            : (visibleFilters.Contains(targetCat) ? targetCat : ButtonActionCategory.BasicKeys);

        SyncSubEditorInputs(def);
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void ClearEditingAction()
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return;
        gesture.Clear();
        SyncSubEditorInputs(ConfiguredButtonAction.Disabled);
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void OpenShortcutPicker()
    {
        if (IsNativeKeyboardLocked) return;
        var current = EditingConfiguredAction;
        if (ButtonActionCatalog.UsesShortcut(current.Action)) RequestOpenShortcutPicker?.Invoke(current.Action, current.Shortcut);
    }

    public void ApplyCustomShortcut(string? shortcut, ButtonAction? action = null)
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return;
        var targetAction = action ?? (ButtonActionCatalog.UsesShortcut(gesture.Action) ? gesture.Action : ButtonAction.CustomShortcut);
        if (!ButtonActionCatalog.UsesShortcut(targetAction)) return;
        string? normalized = string.IsNullOrWhiteSpace(shortcut) ? null : shortcut.Trim();
        if (normalized != null && !NativeInputSender.TryParseShortcut(normalized, out _, out _))
        {
            ShortcutValidationError = $"看不懂「{normalized}」这个快捷键。";
            return;
        }
        ShortcutValidationError = string.Empty;
        SelectedCategory = ButtonActionCategory.Custom;
        var next = new ConfiguredButtonAction { Action = targetAction, Shortcut = normalized };
        gesture.SetConfigured(next);
        SyncSubEditorInputs(next);
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void ClearCustomShortcut()
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return;
        ShortcutValidationError = string.Empty;
        var next = gesture.Configured.Clone();
        next.Shortcut = null;
        gesture.SetConfigured(next);
        SyncSubEditorInputs(next);
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void ApplySettingsUrlTemplate()
    {
        UrlInput = "ms-settings:bluetooth";
    }

    [RelayCommand]
    public void ClearUrl()
    {
        UrlInput = string.Empty;
        UrlTestFeedback = string.Empty;
    }

    [RelayCommand]
    public void TestOpenUrl()
    {
        string? failure = null;
        bool ok = WindowsApplicationLauncher.OpenUrl(UrlInput, reason => failure = reason);
        IsUrlTestSuccess = ok;
        UrlTestFeedback = ok ? "已经试着打开了。" : failure ?? "这个网址打不开。";
    }

    public bool AddCustomApplication(string executablePath, string? applicationUserModelId = null, string? catalogName = null)
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return false;

        string? pathError = ApplicationPathPolicy.Validate(executablePath, applicationUserModelId);
        if (pathError != null)
        {
            ActionFeedback.ReportFailure("添加自定义应用", pathError);
            return false;
        }

        string normalizedPath = Path.GetFullPath(executablePath.Trim());
        var applications = _config.Current.CustomApplications;
        var existing = applicationUserModelId == null ? null : applications.FirstOrDefault(a =>
            string.Equals(a.ApplicationUserModelId, applicationUserModelId, StringComparison.OrdinalIgnoreCase));
        existing ??= applications.FirstOrDefault(a => a.ApplicationUserModelId == null &&
            string.Equals(a.ExecutablePath, normalizedPath, StringComparison.OrdinalIgnoreCase));

        string profileId;
        if (existing != null)
        {
            if (existing.ApplicationUserModelId == null && applicationUserModelId != null)
                _config.Update(_ => existing.ApplicationUserModelId = applicationUserModelId);
            profileId = existing.Id;
        }
        else
        {
            string displayName = catalogName ?? Path.GetFileNameWithoutExtension(normalizedPath);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = normalizedPath;
            var profile = new CustomApplicationProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = displayName,
                ExecutablePath = normalizedPath,
                ApplicationUserModelId = applicationUserModelId,
                FocusStrategy = CustomApplicationFocusStrategy.None
            };
            _config.Update(cfg => cfg.CustomApplications.Add(profile));
            profileId = profile.Id;
        }

        SelectCustomApplication(profileId);
        return true;
    }

    [RelayCommand]
    public void SelectCustomApplication(string profileId)
    {
        if (IsNativeKeyboardLocked || GetEditingGesture() is not { } gesture) return;
        var next = gesture.Configured.Clone();
        next.Action = ButtonAction.OpenCustomApplication;
        next.ApplicationProfileId = profileId;
        gesture.SetConfigured(next);
        SyncSubEditorInputs(next);
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    public void SetCustomAppFocusStrategy(CustomApplicationFocusStrategy strategy)
    {
        if (SelectedCustomApplication is not { } profile) return;
        _config.Update(cfg =>
        {
            var stored = cfg.CustomApplications.FirstOrDefault(a => a.Id == profile.Id);
            if (stored != null) stored.FocusStrategy = strategy;
        });
        NotifyEditorProperties();
    }

    public void SetCustomAppFocusShortcut(string? shortcut)
    {
        if (SelectedCustomApplication is not { } profile) return;
        string? normalized = string.IsNullOrWhiteSpace(shortcut) ? null : shortcut.Trim();
        if (normalized != null && !NativeInputSender.TryParseShortcut(normalized, out _, out _))
        {
            CustomAppShortcutError = $"看不懂「{normalized}」这个快捷键。";
            return;
        }
        CustomAppShortcutError = string.Empty;
        _config.Update(cfg =>
        {
            var stored = cfg.CustomApplications.FirstOrDefault(a => a.Id == profile.Id);
            if (stored != null) stored.FocusShortcut = normalized;
        });
        CustomAppFocusShortcutInput = normalized ?? string.Empty;
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void ClearCustomAppFocusShortcut() => SetCustomAppFocusShortcut(null);

    [RelayCommand]
    public void DeleteCustomApplication(string profileId)
    {
        _config.Update(cfg => cfg.CustomApplications.RemoveAll(a => a.Id == profileId));
        if (EditingConfiguredAction.ApplicationProfileId == profileId && GetEditingGesture() is { } gesture)
        {
            var next = gesture.Configured.Clone();
            next.ApplicationProfileId = null;
            gesture.SetConfigured(next);
        }
        RefreshEditorCollections();
        NotifyEditorProperties();
    }

    [RelayCommand]
    public void TestCustomApplication()
    {
        if (SelectedCustomApplication is { } profile)
        {
            WindowsApplicationLauncher.LaunchOrActivateCustom(profile);
        }
    }

    public ConfiguredButtonAction GetConfiguredAction(RemoteButton button, ButtonTrigger trigger)
    {
        var item = CurrentMappings.FirstOrDefault(m => m.Button == button);
        return item?.GetGesture(trigger).Configured ?? ConfiguredButtonAction.Disabled;
    }

    public string GetActionSummary(RemoteButton button, ButtonTrigger trigger, bool detailed = false)
    {
        var configured = GetConfiguredAction(button, trigger);
        var single = GetConfiguredAction(button, ButtonTrigger.SingleClick);
        return ButtonActionCatalog.FormatActionSummary(
            button,
            trigger,
            configured,
            single,
            ResolveCustomApplicationName,
            detailed,
            SelectedDevice?.ModelType);
    }

    private string? ResolveCustomApplicationName(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        return _config.Current.CustomApplications
            .FirstOrDefault(a => string.Equals(a.Id, profileId, StringComparison.Ordinal))
            ?.DisplayName;
    }

    internal void NotifyHardwarePress(RemoteButton button) => NotifyHardwareButtonState(button, isDown: true);

    /// <summary>
    /// 清掉所有「正在按下」的卡片。离开映射页、换选中设备时调用 ——
    /// 那之后松开事件不会再转到这里，不清就会一直亮着。
    /// </summary>
    internal void ClearPressedState()
    {
        if (_activeButtons.Count == 0) return;
        _activeButtons.Clear();
        foreach (var item in CurrentMappings)
        {
            item.IsPressed = false;
        }
        CanvasStateChanged?.Invoke();
    }

    internal void NotifyHardwareButtonState(RemoteButton button, bool isDown)
    {
        if (isDown)
        {
            _activeButtons.Add(button);
            // 正在编辑某张卡时不换选中项，否则手上的编辑会被按键顶掉。
            if (!IsEditorOpen)
            {
                SelectButton(button);
            }
            HardwareButtonPressed?.Invoke(button);
        }
        else
        {
            _activeButtons.Remove(button);
        }

        // 按下的键把卡片点亮，松开就熄灭。这里按集合整体刷新，
        // 不用记「上一次点的是哪张」，漏掉松开事件也不会残留。
        foreach (var item in CurrentMappings)
        {
            item.IsPressed = _activeButtons.Contains(item.Button);
        }

        CanvasStateChanged?.Invoke();
    }

    [RelayCommand]
    public void ClearSelectedMapping()
    {
        if (SelectedMapping != null)
        {
            SelectedMapping.Clear();
            SaveMappings();
            RefreshEditorCollections();
            NotifyEditorProperties();
        }
    }

    public void ResetToDefaults()
    {
        if (IsApplicationMapping) return;
        var selectedDev = SelectedDevice;
        if (selectedDev != null && _config.Current.Devices.Contains(selectedDev))
        {
            var defaults = RemoteDevice.CreateDefaultMappings(selectedDev.ModelType);
            _drafts.Remove(selectedDev.Id);
            _config.Update(cfg =>
            {
                if (cfg.Devices.Contains(selectedDev))
                {
                    selectedDev.Mappings = defaults;
                }
            });
            EditingButton = null;
            EditingTrigger = null;
            LoadMappings();
            NotifyEditorProperties();
        }
    }

    public void SyncSelectedDeviceWithConfig()
    {
        SyncDevicesCollection();
        var targetId = _config.Current.SelectedDeviceId;
        if (!string.IsNullOrEmpty(targetId))
        {
            var match = Devices.FirstOrDefault(d => d.Id == targetId);
            if (match != null)
            {
                if (SelectedDevice == null || SelectedDevice.Id != match.Id)
                {
                    SelectedDevice = match;
                }
                else
                {
                    // The wizard may re-save the same device with a different set of
                    // application profiles; keep the scope dropdown in sync.
                    RefreshApplicationScopes();
                    LoadMappings();
                }
                return;
            }
        }
        else if (SelectedDevice == null && Devices.Count > 0)
        {
            SelectedDevice = Devices[0];
            return;
        }
    }

    private void SyncDevicesCollection()
    {
        if (_isSyncingDevices) return;
        _isSyncingDevices = true;
        try
        {
            var desired = ConfigService.DeduplicateDevices(_config.Current.Devices, _config.Current.SelectedDeviceId);
            var configuredIds = desired.Select(d => d.Id).ToHashSet();

            foreach (var staleId in _drafts.Keys.Where(id => !configuredIds.Contains(id)).ToArray())
            {
                _drafts.Remove(staleId);
            }

            for (int i = Devices.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(Devices[i]))
                {
                    Devices.RemoveAt(i);
                }
            }

            for (int targetIndex = 0; targetIndex < desired.Count; targetIndex++)
            {
                var item = desired[targetIndex];
                int currentIndex = Devices.IndexOf(item);
                if (currentIndex < 0)
                {
                    Devices.Insert(targetIndex, item);
                }
                else if (currentIndex != targetIndex)
                {
                    Devices.Move(currentIndex, targetIndex);
                }
            }

            OnPropertyChanged(nameof(HasDevices));
        }
        finally
        {
            _isSyncingDevices = false;
        }
    }

    public void SyncWithDevices()
    {
        SyncDevicesCollection();
        if (SelectedDevice != null && !_config.Current.Devices.Contains(SelectedDevice))
        {
            var replacement = !string.IsNullOrEmpty(_config.Current.SelectedDeviceId)
                ? Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId)
                : null;
            SelectedDevice = replacement ?? Devices.FirstOrDefault();
            if (SelectedDevice == null)
            {
                LoadMappings();
            }
            return;
        }
        LoadMappings();
    }

    private bool _legacyApplicationProfilesPurged;

    /// <summary>
    /// 清掉旧版本留下的「按应用覆盖」数据，只清一次。
    ///
    /// 这个清理是必要的，不能只把界面藏起来：运行时仍会按前台程序去找这些覆盖，
    /// 留着就会出现「某些程序下按键行为和设置不一致」且无从修改的怪现象。
    /// </summary>
    private void PurgeLegacyApplicationProfiles()
    {
        if (_legacyApplicationProfilesPurged) return;
        _legacyApplicationProfilesPurged = true;

        var devicesWithProfiles = _config.Current.Devices
            .Where(d => d.ApplicationButtonProfiles.Count > 0)
            .ToList();
        if (devicesWithProfiles.Count == 0) return;

        int total = devicesWithProfiles.Sum(d => d.ApplicationButtonProfiles.Count);
        AppLogger.Info(
            $"按应用单独设置的映射已不再支持，清除遗留覆盖 {total} 条（涉及 {devicesWithProfiles.Count} 个遥控器）",
            "KeyMapping");
        _config.Update(_ =>
        {
            foreach (var device in devicesWithProfiles)
            {
                device.ApplicationButtonProfiles = [];
            }
        });
    }

    public void LoadMappings()
    {
        SyncDevicesCollection();

        // 「按应用单独一套映射」这个功能已经从界面上去掉了：它原来占着映射页
        // 最上面一整排下拉框和按钮，而实际只有一个遥控器、一套按键，没人会去按程序分。
        // 但旧配置里可能还留着这类覆盖 —— 运行时 MainViewModel 仍会按前台程序匹配它，
        // 结果就是「通用映射里明明设了，用某个程序时却不对」，而界面上已经找不到地方改。
        // 所以这里一次性把遗留的按应用覆盖清掉，只保留一套通用映射。
        PurgeLegacyApplicationProfiles();

        CurrentMappings.Clear();

        if (SelectedDevice != null && !_config.Current.Devices.Contains(SelectedDevice))
        {
            SelectedDevice = Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId)
                ?? Devices.FirstOrDefault();
            return;
        }

        if (SelectedDevice == null && Devices.Count > 0)
        {
            SelectedDevice = Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId)
                ?? Devices[0];
            return;
        }

        var selectedDev = SelectedDevice;
        if (selectedDev != null)
        {
            var profile = ActiveApplicationProfile;
            if (profile == null && _drafts.TryGetValue(selectedDev.Id, out var draft))
            {
                foreach (var item in draft) CurrentMappings.Add(item);
                SelectedMapping = CurrentMappings.FirstOrDefault(m => m.Button == RemoteButton.Ok)
                    ?? CurrentMappings.FirstOrDefault();
                CanvasStateChanged?.Invoke();
                return;
            }

            if (selectedDev.Mappings == null || selectedDev.Mappings.Count == 0)
            {
                var defaults = RemoteDevice.CreateDefaultMappings(selectedDev.ModelType);
                _config.Update(cfg =>
                {
                    if (cfg.Devices.Contains(selectedDev))
                    {
                        selectedDev.Mappings = defaults;
                    }
                });
            }

            var ownerMappings = selectedDev.Mappings ?? [];
            var buttons = GetSupportedButtonsForModel(selectedDev.ModelType, ownerMappings);
            var owner = selectedDev;
            foreach (var button in buttons)
            {
                var mapping = ownerMappings.FirstOrDefault(m => m.Button == button)
                    ?? new ButtonMapping { Button = button };
                if (profile != null) mapping = profile.Resolve(mapping).Clone();
                mapping.MigrateLegacyIfNeeded();
                CurrentMappings.Add(new MappingItemViewModel(mapping, profile == null
                    ? () => OnMappingItemModified(owner)
                    : () => SaveApplicationMapping(owner, profile, mapping)));
            }
            if (profile == null) _drafts[owner.Id] = CurrentMappings.ToList();
        }

        SelectedMapping = CurrentMappings.FirstOrDefault(m => m.Button == RemoteButton.Ok)
            ?? CurrentMappings.FirstOrDefault();
        CanvasStateChanged?.Invoke();
    }

    private static RemoteButton[] GetSupportedButtonsForModel(RemoteModelType modelType, IReadOnlyList<ButtonMapping> ownerMappings)
    {
        // 只服务 Chromecast 语音遥控器，可设置的键固定为这一套。
        _ = modelType;
        _ = ownerMappings;
        return
        [
            RemoteButton.Power, RemoteButton.Up, RemoteButton.Left, RemoteButton.Ok, RemoteButton.Right, RemoteButton.Down,
            RemoteButton.Back, RemoteButton.Home, RemoteButton.VolumeUp, RemoteButton.VolumeDown, RemoteButton.Mute,
            RemoteButton.YouTube, RemoteButton.Netflix, RemoteButton.Input
        ];
    }

    private void OnMappingItemModified(RemoteDevice ownerDevice)
    {
        if (!_config.Current.Devices.Contains(ownerDevice))
        {
            _drafts.Remove(ownerDevice.Id);
            return;
        }

        if (!_drafts.TryGetValue(ownerDevice.Id, out var ownerDraft))
        {
            return;
        }

        if (ReferenceEquals(SelectedDevice, ownerDevice))
        {
            MappingRevision++;
            OnPropertyChanged(nameof(MappingRevision));
            CanvasStateChanged?.Invoke();
        }

        var visibleButtons = ownerDraft.Select(i => i.Button).ToHashSet();
        var merged = (ownerDevice.Mappings ?? []).Where(m => !visibleButtons.Contains(m.Button))
            .Concat(ownerDraft.Select(i => i.Source)).ToList();
        _config.Update(cfg =>
        {
            if (cfg.Devices.Contains(ownerDevice))
            {
                ownerDevice.Mappings = merged;
            }
        });
    }

    [RelayCommand]
    public void SaveMappings()
    {
        if (IsApplicationMapping) return;
        var selectedDev = SelectedDevice;
        if (selectedDev != null && _config.Current.Devices.Contains(selectedDev))
        {
            var sourceItems = _drafts.TryGetValue(selectedDev.Id, out var draft) ? draft : CurrentMappings.ToList();
            var visibleButtons = sourceItems.Select(i => i.Button).ToHashSet();
            var merged = (selectedDev.Mappings ?? []).Where(m => !visibleButtons.Contains(m.Button))
                .Concat(sourceItems.Select(i => i.Source)).ToList();
            _config.Update(cfg =>
            {
                if (cfg.Devices.Contains(selectedDev))
                {
                    selectedDev.Mappings = merged;
                }
            });
        }
    }

    private MappingGestureViewModel? GetEditingGesture()
    {
        if (EditingButton is not { } btn || EditingTrigger is not { } trig) return null;
        return CurrentMappings.FirstOrDefault(m => m.Button == btn)?.GetGesture(trig);
    }

    private void SyncSubEditorInputs(ConfiguredButtonAction configured)
    {
        _isSyncingSubEditorInputs = true;
        try
        {
            CustomShortcutInput = configured.Shortcut ?? string.Empty;
            ShortcutValidationError = string.Empty;

            UrlInput = configured.Url ?? string.Empty;
            UrlTestFeedback = string.Empty;
            OnPropertyChanged(nameof(HasUrlInput));
            OnPropertyChanged(nameof(IsUrlValid));
            OnPropertyChanged(nameof(ShowInvalidUrlHint));

            SnippetInput = configured.Text ?? string.Empty;

            CustomAppFocusShortcutInput = SelectedCustomApplication?.FocusShortcut ?? string.Empty;
            CustomAppShortcutError = string.Empty;
        }
        finally
        {
            _isSyncingSubEditorInputs = false;
        }
    }

    /// <summary>动作列表左侧的小图标。没有专属形状的按分类给一个，保证每项都有，不会一行有图标一行没有。</summary>
    internal static IconKind GetActionGlyph(ButtonAction action) => action switch
    {
        ButtonAction.ArrowUp or ButtonAction.ScrollUp => IconKind.ArrowUp,
        ButtonAction.ArrowDown or ButtonAction.ScrollDown => IconKind.ArrowDown,
        ButtonAction.ArrowLeft or ButtonAction.DesktopLeft => IconKind.ArrowLeft,
        ButtonAction.ArrowRight or ButtonAction.DesktopRight => IconKind.ArrowRight,
        ButtonAction.VolumeUp => IconKind.Volume,
        ButtonAction.VolumeDown => IconKind.VolumeLow,
        ButtonAction.VolumeMute => IconKind.Mute,
        ButtonAction.PlayPause => IconKind.Play,
        ButtonAction.MinimizeWindow => IconKind.Remove,
        ButtonAction.DeleteBackward or ButtonAction.DeleteLine => IconKind.Delete,
        ButtonAction.Copy or ButtonAction.Cut or ButtonAction.Paste => IconKind.Copy,
        ButtonAction.Refresh or ButtonAction.RepeatSingleClick => IconKind.Refresh,
        ButtonAction.CloseWindow or ButtonAction.QuitApp or ButtonAction.Disabled => IconKind.Close,
        ButtonAction.LockScreen => IconKind.Shield,
        ButtonAction.ContextMenu => IconKind.Menu,
        ButtonAction.ToggleVoice => IconKind.Microphone,
        ButtonAction.FocusInput => IconKind.Keyboard,
        ButtonAction.OpenCommonPhrases or ButtonAction.TextSnippet => IconKind.Document,
        ButtonAction.DirectPassthrough => IconKind.Lightning,
        _ => GetCategoryGlyph(ButtonActionCatalog.GetCategory(action))
    };

    private static IconKind GetCategoryGlyph(ButtonActionCategory category) => category switch
    {
        ButtonActionCategory.BasicKeys => IconKind.Keyboard,
        ButtonActionCategory.SystemAndMedia => IconKind.Settings,
        ButtonActionCategory.Applications => IconKind.Star,
        ButtonActionCategory.CommonPhrases => IconKind.Document,
        ButtonActionCategory.Custom => IconKind.Edit,
        _ => IconKind.Star
    };

    private void RefreshEditorCollections()
    {
        VisibleCategories.Clear();
        VisibleActionOptions.Clear();
        CustomApplications.Clear();

        if (EditingButton is not { } btn || EditingTrigger is not { } trig || IsNativeKeyboardLocked) return;

        var modelType = SelectedDevice?.ModelType;
        var visibleCats = ButtonActionCatalog.GetVisibleCategories(btn, trig, modelType);
        if (!visibleCats.Contains(SelectedCategory))
        {
            SelectedCategory = ButtonActionCategory.BasicKeys;
        }

        foreach (var cat in visibleCats)
        {
            VisibleCategories.Add(new CategoryFilterItemViewModel
            {
                Category = cat,
                Title = ButtonActionCatalog.GetCategoryDisplayName(cat),
                IsSelected = cat == SelectedCategory
            });
        }

        var installedApps = _installedAppsOverride ?? WindowsApplicationLauncher.DetectInstalledPresetApplications();
        var currentAction = EditingConfiguredAction.Action;
        var pickerActions = ButtonActionCatalog.GetPickerActions(installedApps, currentAction, btn, trig, modelType);

        foreach (var action in pickerActions.Where(a => ButtonActionCatalog.GetCategory(a) == SelectedCategory))
        {
            var preset = ButtonActionCatalog.GetPresetApplication(action);
            bool available = preset == null || installedApps.Contains(preset.Value);
            string title = ButtonActionCatalog.GetDisplayName(action) + (available ? string.Empty : "（没装）");
            string? badge = action == ButtonAction.DirectPassthrough
                ? ButtonActionCatalog.GetDirectPassthroughBadgeLabel(btn, modelType)
                : ButtonActionCatalog.GetShortcutBadge(action);
            VisibleActionOptions.Add(new ActionOptionViewModel
            {
                Action = action,
                DisplayName = title,
                Glyph = GetActionGlyph(action),
                ShortcutBadge = badge,
                IsSelected = currentAction == action,
                IsAvailable = available
            });
        }

        string? selectedProfileId = EditingConfiguredAction.ApplicationProfileId;
        foreach (var profile in _config.Current.CustomApplications)
        {
            CustomApplications.Add(new CustomApplicationItemViewModel
            {
                Id = profile.Id,
                DisplayName = profile.DisplayName,
                ExecutablePath = profile.ExecutablePath,
                IsSelected = string.Equals(profile.Id, selectedProfileId, StringComparison.Ordinal)
            });
        }
    }

    private void NotifyEditorProperties()
    {
        OnPropertyChanged(nameof(EditingConfiguredAction));
        OnPropertyChanged(nameof(IsNativeKeyboardLocked));
        OnPropertyChanged(nameof(CanClearEditingAction));
        OnPropertyChanged(nameof(IsEditingDisabled));
        OnPropertyChanged(nameof(IsDirectPassthroughLockActive));
        OnPropertyChanged(nameof(ShowLongPressHoldRepeatOption));
        OnPropertyChanged(nameof(IsHoldRepeatSelected));
        OnPropertyChanged(nameof(ShowRepeatNeedsClickWarning));
        OnPropertyChanged(nameof(ShowCategoryGrid));
        OnPropertyChanged(nameof(ActionGridColumns));
        OnPropertyChanged(nameof(ShowDirectPassthroughHelp));
        OnPropertyChanged(nameof(DirectPassthroughHelpText));
        OnPropertyChanged(nameof(DirectPassthroughActiveNote));
        OnPropertyChanged(nameof(ShowGenericActionGrid));
        OnPropertyChanged(nameof(ShowPhraseActionRow));
        OnPropertyChanged(nameof(PhraseOpenOption));
        OnPropertyChanged(nameof(PhraseSnippetOption));
        OnPropertyChanged(nameof(HasPhraseOpenOption));
        OnPropertyChanged(nameof(HasPhraseSnippetOption));
        OnPropertyChanged(nameof(ShowCustomShortcutEditor));
        OnPropertyChanged(nameof(ShowTemporaryVoiceShortcutHelp));
        OnPropertyChanged(nameof(TemporaryVoiceShortcutMatchesDefault));
        OnPropertyChanged(nameof(ShowOpenUrlEditor));
        OnPropertyChanged(nameof(ShowTextSnippetEditor));
        OnPropertyChanged(nameof(ShowCustomApplicationEditor));
        OnPropertyChanged(nameof(CustomShortcutDisplay));
        OnPropertyChanged(nameof(HasCustomShortcutValue));
        OnPropertyChanged(nameof(SelectedCustomApplication));
        OnPropertyChanged(nameof(HasSelectedCustomApplication));
        OnPropertyChanged(nameof(IsCustomAppNoneStrategy));
        OnPropertyChanged(nameof(IsCustomAppShortcutStrategy));
        OnPropertyChanged(nameof(HasCustomAppFocusShortcut));
        OnPropertyChanged(nameof(TriggerTimingHint));
        OnPropertyChanged(nameof(IsTriggerTimingWarning));
        OnPropertyChanged(nameof(HasTriggerTimingHint));
    }
}
