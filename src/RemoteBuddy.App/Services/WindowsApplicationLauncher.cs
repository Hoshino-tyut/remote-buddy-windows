// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Platform.Windows.Input;

namespace RemoteBuddy.App.Services;

internal static class WindowsApplicationLauncher
{
    private const int SwRestore = 9;

    private sealed record PresetSpec(
        string[] ProcessNames,
        string[] ExeNames,
        string[] CandidatePaths,
        string? UriFallback = null);

    private static readonly IReadOnlyDictionary<PresetApplication, PresetSpec> PresetSpecs =
        new Dictionary<PresetApplication, PresetSpec>
        {
            [PresetApplication.RemoteBuddy] = new(["RemoteBuddy.App"], ["RemoteBuddy.App.exe"], []),
            [PresetApplication.WeChat] = new(
                ["WeChat", "Weixin"],
                ["WeChat.exe", "Weixin.exe"],
                [
                    @"%ProgramFiles%\Tencent\WeChat\WeChat.exe",
                    @"%ProgramFiles(x86)%\Tencent\WeChat\WeChat.exe",
                    @"%ProgramFiles%\Tencent\Weixin\Weixin.exe"
                ]),
            [PresetApplication.WeCom] = new(
                ["WXWork"],
                ["WXWork.exe"],
                [
                    @"%ProgramFiles%\WXWork\WXWork.exe",
                    @"%ProgramFiles(x86)%\WXWork\WXWork.exe"
                ]),
            [PresetApplication.Feishu] = new(
                ["Feishu", "Lark"],
                ["Feishu.exe", "Lark.exe"],
                [
                    @"%LocalAppData%\Programs\Feishu\Feishu.exe",
                    @"%ProgramFiles%\Feishu\Feishu.exe",
                    @"%LocalAppData%\Programs\Lark\Lark.exe"
                ]),
            [PresetApplication.DingTalk] = new(
                ["DingTalk"],
                ["DingtalkLauncher.exe", "DingTalk.exe"],
                [
                    @"%ProgramFiles(x86)%\DingDing\DingtalkLauncher.exe",
                    @"%ProgramFiles%\DingDing\DingtalkLauncher.exe"
                ]),
            [PresetApplication.Slack] = new(
                ["slack"],
                ["slack.exe"],
                [
                    @"%LocalAppData%\slack\slack.exe",
                    @"%ProgramFiles%\Slack\slack.exe"
                ]),
            [PresetApplication.ChatGPT] = new(
                ["ChatGPT"],
                ["ChatGPT.exe"],
                [
                    @"%LocalAppData%\Programs\ChatGPT\ChatGPT.exe",
                    @"%ProgramFiles%\OpenAI\ChatGPT\ChatGPT.exe"
                ]),
            [PresetApplication.Claude] = new(
                ["Claude"],
                ["Claude.exe"],
                [
                    @"%LocalAppData%\AnthropicClaude\Claude.exe",
                    @"%LocalAppData%\Programs\Claude\Claude.exe"
                ]),
            [PresetApplication.DeepSeek] = new(
                ["DeepSeek", "DeepSeek Harness"],
                ["DeepSeek.exe"],
                [
                    @"%LocalAppData%\Programs\DeepSeek\DeepSeek.exe"
                ]),
            [PresetApplication.WorkBuddy] = new(
                ["WorkBuddy"],
                ["WorkBuddy.exe"],
                [
                    @"%LocalAppData%\Programs\WorkBuddy\WorkBuddy.exe",
                    @"%ProgramFiles%\WorkBuddy\WorkBuddy.exe"
                ]),
            [PresetApplication.Antigravity] = new(
                ["Antigravity", "Antigravity Agent"],
                ["Antigravity.exe"],
                [
                    @"%LocalAppData%\Programs\Antigravity\Antigravity.exe",
                    @"%ProgramFiles%\Antigravity\Antigravity.exe"
                ]),
            [PresetApplication.Cursor] = new(
                ["Cursor"],
                ["Cursor.exe"],
                [
                    @"%LocalAppData%\Programs\cursor\Cursor.exe",
                    @"%ProgramFiles%\Cursor\Cursor.exe"
                ]),
            [PresetApplication.VSCode] = new(
                ["Code"],
                ["Code.exe"],
                [
                    @"%LocalAppData%\Programs\Microsoft VS Code\Code.exe",
                    @"%ProgramFiles%\Microsoft VS Code\Code.exe"
                ]),
            [PresetApplication.WindowsTerminal] = new(
                ["WindowsTerminal"],
                ["wt.exe"],
                [
                    @"%LocalAppData%\Microsoft\WindowsApps\wt.exe"
                ]),
            [PresetApplication.Chrome] = new(
                ["chrome"],
                ["chrome.exe"],
                [
                    @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                    @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
                    @"%LocalAppData%\Google\Chrome\Application\chrome.exe"
                ]),
            [PresetApplication.Edge] = new(
                ["msedge"],
                ["msedge.exe"],
                [
                    @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
                    @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"
                ]),
            [PresetApplication.NeteaseMusic] = new(
                ["cloudmusic"],
                ["cloudmusic.exe"],
                [
                    @"%ProgramFiles(x86)%\Netease\CloudMusic\cloudmusic.exe",
                    @"%ProgramFiles%\Netease\CloudMusic\cloudmusic.exe"
                ]),
            [PresetApplication.Spotify] = new(
                ["Spotify"],
                ["Spotify.exe"],
                [
                    @"%AppData%\Spotify\Spotify.exe",
                    @"%LocalAppData%\Microsoft\WindowsApps\Spotify.exe"
                ]),
            [PresetApplication.Explorer] = new(
                ["explorer"],
                ["explorer.exe"],
                [
                    @"%SystemRoot%\explorer.exe"
                ])
        };

    private static readonly object CacheLock = new();
    private static HashSet<PresetApplication>? _cachedInstalled;
    private static DateTime _cacheTimestampUtc;

    public static IReadOnlySet<PresetApplication> DetectInstalledPresetApplications(bool forceRefresh = false)
    {
        lock (CacheLock)
        {
            if (!forceRefresh && _cachedInstalled != null && (DateTime.UtcNow - _cacheTimestampUtc) < TimeSpan.FromSeconds(30))
            {
                return _cachedInstalled;
            }
        }

        var installed = new HashSet<PresetApplication>
        {
            PresetApplication.RemoteBuddy,
            PresetApplication.Explorer
        };

        foreach (var (app, spec) in PresetSpecs)
        {
            if (installed.Contains(app)) continue;
            if (ResolvePresetLaunchTarget(app, spec) != null || IsAnyProcessRunning(spec.ProcessNames))
            {
                installed.Add(app);
            }
        }

        lock (CacheLock)
        {
            _cachedInstalled = installed;
            _cacheTimestampUtc = DateTime.UtcNow;
            return _cachedInstalled;
        }
    }

    public static bool LaunchOrActivatePreset(
        PresetApplication app,
        Action? activateRemoteBuddy = null,
        Action<string>? showFailure = null)
    {
        if (app == PresetApplication.RemoteBuddy)
        {
            activateRemoteBuddy?.Invoke();
            return true;
        }

        showFailure ??= reason => ActionFeedback.ReportFailure("打开应用", reason);
        if (!PresetSpecs.TryGetValue(app, out var spec))
        {
            showFailure("该应用的启动配置不可用，请重新选择按键动作。");
            return false;
        }

        if (TryActivateRunningProcess(spec.ProcessNames))
        {
            return true;
        }

        string? launchTarget = ResolvePresetLaunchTarget(app, spec);
        if (string.IsNullOrWhiteSpace(launchTarget))
        {
            if (!string.IsNullOrWhiteSpace(spec.UriFallback))
            {
                return OpenUrl(spec.UriFallback, showFailure);
            }
            AppLogger.Warn($"Preset application not found: {app}", "WindowsApplicationLauncher");
            showFailure($"找不到 {app}。请确认该应用已安装。");
            return false;
        }

        return OpenApplicationTarget(launchTarget, showFailure);
    }

    public static bool LaunchOrActivateCustom(
        CustomApplicationProfile? profile,
        Action<string>? showFailure = null) =>
        LaunchOrActivateCustom(profile, OpenApplicationTarget, showFailure);

    internal static bool IsValidPackagedApplicationId(string? appId) =>
        !string.IsNullOrEmpty(appId) && appId.Length <= 130 &&
        appId.Count(c => c == '!') == 1 && !appId.StartsWith('!') && !appId.EndsWith('!') &&
        appId.All(c => char.IsAsciiLetterOrDigit(c) || c is '!' or '.' or '_' or '-');

    internal static bool LaunchOrActivateCustom(
        CustomApplicationProfile? profile,
        Func<string, Action<string>, bool> launch,
        Action<string>? showFailure = null)
    {
        showFailure ??= reason => ActionFeedback.ReportFailure("打开自定义应用", reason);
        if (profile?.ApplicationUserModelId is { } appId)
        {
            if (!IsValidPackagedApplicationId(appId))
            {
                showFailure("应用标识无效，请从已安装应用列表重新选择。");
                return false;
            }

            if (!launch($@"shell:AppsFolder\{appId}", showFailure)) return false;

            if (profile.FocusStrategy == CustomApplicationFocusStrategy.KeyboardShortcut &&
                !string.IsNullOrWhiteSpace(profile.FocusShortcut))
            {
                _ = FocusAfterLaunchAsync(foreground => string.Equals(appId,
                    ForegroundApplication.TryReadApplicationUserModelId(foreground.ProcessId),
                    StringComparison.OrdinalIgnoreCase), profile.FocusShortcut, showFailure);
            }
            return true;
        }

        if (profile == null || string.IsNullOrWhiteSpace(profile.ExecutablePath))
        {
            showFailure("请在按键映射中重新选择要打开的应用。");
            return false;
        }
        if (!File.Exists(profile.ExecutablePath))
        {
            AppLogger.Warn($"Custom application executable missing: {profile.ExecutablePath}", "WindowsApplicationLauncher");
            showFailure("找不到已配置的程序文件。请检查应用是否已移动或卸载。");
            return false;
        }

        string executable = Path.GetFullPath(profile.ExecutablePath);
        string processName = Path.GetFileNameWithoutExtension(executable);
        nint window = FindRunningWindow([processName], executable);
        if (window != 0)
        {
            if (!ActivateWindow(window))
            {
                showFailure("无法将已运行的目标应用切换到前台。");
                return false;
            }
        }
        else if (!launch(executable, showFailure))
        {
            return false;
        }

        if (profile.FocusStrategy == CustomApplicationFocusStrategy.KeyboardShortcut &&
            !string.IsNullOrWhiteSpace(profile.FocusShortcut))
        {
            string shortcut = profile.FocusShortcut;
            _ = FocusAfterLaunchAsync(foreground => string.Equals(executable,
                foreground.ExecutablePath, StringComparison.OrdinalIgnoreCase), shortcut, showFailure);
        }

        return true;
    }

    private static async Task FocusAfterLaunchAsync(
        Func<ForegroundApplication, bool> isTarget, string shortcut, Action<string> showFailure)
    {
        // 这是「应用刚起来、顺手补一下焦点」的后台活，调用方不等它。
        // 任何一环抛出来都会变成没人接的未观察异常，就地兜住记一行就行。
        try
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(2))
            {
                if (ForegroundApplication.Capture() is { } foreground && isTarget(foreground))
                {
                    if (foreground.IsExactForegroundWindow())
                    {
                        if (!NativeInputSender.SendShortcutClick(shortcut))
                            showFailure("无法向目标应用发送聚焦快捷键。");
                        return;
                    }
                }
                await Task.Delay(60).ConfigureAwait(false);
            }

            showFailure("目标应用未进入前台，未发送聚焦快捷键。");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"补发聚焦快捷键失败：{ex.Message}", "WindowsApplicationLauncher");
        }
    }

    public static bool OpenUrl(string? rawUrl, Action<string>? showFailure = null)
    {
        showFailure ??= reason => ActionFeedback.ReportFailure("打开网址", reason);
        if (!CustomActionUrlPolicy.TryValidateUrl(rawUrl, out var uri) || uri == null)
        {
            showFailure("网址或 URL Scheme 无效。请检查输入后重试。");
            return false;
        }

        return OpenShellTarget(uri.AbsoluteUri, $"open URL '{uri.Scheme}'", showFailure);
    }

    private static bool OpenApplicationTarget(string filePath, Action<string>? showFailure = null) =>
        OpenShellTarget(filePath, $"launch '{filePath}'",
            showFailure ?? (reason => ActionFeedback.ReportFailure("打开应用", reason)));

    private static bool OpenShellTarget(string target, string operation, Action<string> showFailure) => TryOpenShellTarget(
        target,
        operation,
        ExplorerShellLauncher.IsCurrentProcessElevated,
        ExplorerShellLauncher.Open,
        static target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(),
        showFailure);

    internal static bool TryOpenShellTarget(
        string target,
        string operation,
        Func<bool> isElevated,
        Action<string> openViaExplorer,
        Action<string> openDirectly,
        Action<string>? showFailure = null)
    {
        try
        {
            if (isElevated())
                openViaExplorer(target);
            else
                openDirectly(target);

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to {operation}: {ex.Message}", nameof(WindowsApplicationLauncher));
            showFailure?.Invoke(ex.Message);
            return false;
        }
    }

    private static string? ResolvePresetLaunchTarget(PresetApplication app, PresetSpec spec)
    {
        foreach (string rawPath in spec.CandidatePaths)
        {
            string expanded = Environment.ExpandEnvironmentVariables(rawPath);
            if (File.Exists(expanded))
            {
                return expanded;
            }
        }

        foreach (string exeName in spec.ExeNames)
        {
            if (TryResolveAppPathRegistry(exeName, out string? path))
            {
                return path;
            }
        }

        if (TryResolveStartMenuShortcut(app, spec.ProcessNames, out string? lnkPath))
        {
            return lnkPath;
        }

        return null;
    }

    private static bool TryResolveAppPathRegistry(string exeName, out string? resolvedPath)
    {
        resolvedPath = null;
        if (!OperatingSystem.IsWindows()) return false;

        string subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}";
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(subKey);
                if (key?.GetValue(null) is string value && !string.IsNullOrWhiteSpace(value))
                {
                    string cleaned = value.Trim().Trim('"');
                    if (File.Exists(cleaned))
                    {
                        resolvedPath = cleaned;
                        return true;
                    }
                }
            }
            // 注册表读不到就换下一个配置单元；两处都没有还有开始菜单快捷方式兜底。
            catch { }
        }

        return false;
    }

    private static bool TryResolveStartMenuShortcut(PresetApplication app, string[] processNames, out string? shortcutPath)
    {
        shortcutPath = null;
        if (!OperatingSystem.IsWindows()) return false;

        string[] keywords = app switch
        {
            PresetApplication.WeChat => ["WeChat", "微信"],
            PresetApplication.WeCom => ["WeCom", "企业微信", "WXWork"],
            PresetApplication.Feishu => ["Feishu", "飞书", "Lark"],
            PresetApplication.DingTalk => ["DingTalk", "钉钉"],
            PresetApplication.VSCode => ["Visual Studio Code"],
            PresetApplication.WindowsTerminal => ["Terminal", "终端"],
            PresetApplication.NeteaseMusic => ["网易云音乐", "CloudMusic"],
            _ => [app.ToString(), .. processNames]
        };

        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string fileName = Path.GetFileNameWithoutExtension(lnk);
                    if (keywords.Any(k => fileName.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        shortcutPath = lnk;
                        return true;
                    }
                }
            }
            // 某个目录枚举失败就跳过它继续下一个根目录；找不到快捷方式最终会返回「没找到」。
            catch { }
        }

        return false;
    }

    private static bool IsAnyProcessRunning(string[] processNames)
    {
        foreach (string name in processNames)
        {
            try
            {
                if (Process.GetProcessesByName(name).Length > 0) return true;
            }
            // 进程枚举偶尔会被系统拒（权限/竞态），按「没找到」处理；后面还有按窗口找和直接启动两条路。
            catch { }
        }
        return false;
    }

    private static bool TryActivateRunningProcess(string[] processNames)
    {
        nint window = FindRunningWindow(processNames);
        if (window == 0) return false;
        ActivateWindow(window);
        return true;
    }

    private static nint FindRunningWindow(string[] processNames, string? executable = null)
    {
        foreach (string name in processNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }
            try
            {
                foreach (var process in processes)
                {
                    nint window = process.MainWindowHandle;
                    if (window == 0) continue;
                    if (executable == null || string.Equals(executable,
                        ForegroundApplication.ReadExecutablePath((uint)process.Id), StringComparison.OrdinalIgnoreCase))
                        return window;
                }
            }
            // 某个进程取窗口句柄或读路径失败就跳过它，剩下的进程继续找；找不到返回 0 交给上层。
            catch { }
            finally
            {
                foreach (var process in processes) process.Dispose();
            }
        }
        return 0;
    }

    private static bool ActivateWindow(nint window)
    {
        if (IsIconic(window)) ShowWindow(window, SwRestore);
        return SetForegroundWindow(window);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);
}
