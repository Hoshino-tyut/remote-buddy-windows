// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text;

namespace RemoteBuddy.Core.Diagnostics;

/// <summary>
/// Captures the Windows runtime environment and diagnostic summary for troubleshooting
/// and clipboard export, matching the macOS diagnostic export format. Recent log lines are
/// copied verbatim so protocol payloads, handles and identifiers remain available for analysis.
/// </summary>
public sealed record WindowsDiagnosticSnapshot(
    string AppVersion,
    string OsVersion,
    string Architecture,
    bool IsAdministrator,
    bool RemoteConnected,
    int ConnectedRemoteCount,
    string RemoteModel,
    string SpeechModelStatus,
    string EtwCaptureStatus,
    bool RuntimeLogEnabled,
    bool RuntimeLogAvailable,
    string RuntimeLogPath,
    long? RuntimeLogSizeBytes,
    DateTimeOffset? GeneratedAt = null,
    long? SystemUptimeSeconds = null,
    string AppLanguage = "system",
    bool OnboardingCompleted = true,
    bool OnboardingSkipped = false,
    int SavedRemoteCount = 0,
    string SelectedRemoteId = "none",
    string BthPortRegistryStatus = "unknown",
    bool VoiceKeyHookInstalled = false,
    int VoiceAutoStopMinutes = 5,
    IReadOnlyList<string>? EnabledAppIntegrations = null,
    int ApplicationButtonProfileCount = 0,
    bool SettingsSaveFailed = false)
{
    public DateTimeOffset EffectiveGeneratedAt => GeneratedAt ?? DateTimeOffset.UtcNow;

    public string FormattedLogSize => FormatByteSize(RuntimeLogSizeBytes);

    public string BuildSummary()
    {
        string logFile = string.IsNullOrEmpty(RuntimeLogPath) ? "-" : RuntimeLogPath;
        string onboardingStatus = OnboardingCompleted
            ? "已完成 (Completed)"
            : OnboardingSkipped ? "已跳过 (Skipped)" : "未完成 (Incomplete)";
        string integrations = EnabledAppIntegrations is { Count: > 0 }
            ? string.Join(", ", EnabledAppIntegrations)
            : "none";

        List<string> lines =
        [
            "### Remote Buddy 运行环境与诊断信息 / Runtime Diagnostics",
            $"- **应用版本 / App Version:** {AppVersion}",
            $"- **系统版本 / Windows:** {OsVersion} ({Architecture})"
        ];
        if (SystemUptimeSeconds.HasValue)
        {
            lines.Add($"- **系统运行时长 / System Uptime:** {SystemUptimeSeconds.Value}s");
        }
        lines.AddRange(
        [
            $"- **管理员权限 / Administrator:** {(IsAdministrator ? "是 (Yes)" : "否 (No)")}",
            $"- **界面语言 / Language:** {AppLanguage}",
            $"- **引导向导 / Onboarding:** {onboardingStatus}",
            $"- **生成时间 / Generated At:** {EffectiveGeneratedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}",
            string.Empty,
            "#### 设备与驱动 / Devices & Drivers",
            $"- 遥控器连接 / Remote Connected: {(RemoteConnected ? $"已连接 (Yes, {ConnectedRemoteCount})" : "未连接 (No)")} [{RemoteModel}]",
            $"- 已配置遥控器 / Saved Remotes: {SavedRemoteCount} (selected={SelectedRemoteId})",
            $"- 本地识别模型 / Local Speech Model: {SpeechModelStatus}",
            $"- ETW 按键捕获 / ETW Button Capture: {EtwCaptureStatus}",
            $"- BthPort 注册表 / BthPort Registry: {BthPortRegistryStatus}",
            $"- 语音键盘钩子 / Voice Key Hook: installed={VoiceKeyHookInstalled}",
            string.Empty,
            "#### 配置与集成 / Configuration",
            $"- 自动停麦上限 / Voice Auto-Stop: {VoiceAutoStopMinutes} min",
            $"- 已启用应用集成 / App Integrations: {integrations}",
            $"- 按应用按键覆盖 / Per-App Mapping Profiles: {ApplicationButtonProfileCount}",
            $"- 配置健康状态 / Settings Health: save_failed={SettingsSaveFailed}",
            string.Empty,
            "#### 诊断日志 / Runtime Logs",
            $"- 日志记录状态 / Logging Enabled: {(RuntimeLogEnabled ? "已开启 (Enabled)" : "已关闭 (Disabled)")}",
            $"- 日志文件状态 / Log Available: {(RuntimeLogAvailable ? $"存在 ({FormattedLogSize})" : "未找到 (Not Found)")}",
            $"- 日志文件名 / Log File: {logFile}"
        ]);
        return string.Join(Environment.NewLine, lines);
    }

    public string BuildClipboardText(IReadOnlyList<string>? recentLogLines = null)
    {
        string summary = BuildSummary();
        IReadOnlyList<string> lines = recentLogLines ?? AppLogger.GetRecentLogLines();
        if (lines.Count == 0)
        {
            return summary;
        }

        var sb = new StringBuilder(summary.Length + lines.Count * 96 + 80);
        sb.Append(summary);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("### 最近运行日志 / Recent Runtime Log");
        sb.AppendLine();
        sb.AppendLine("~~~text");
        foreach (string line in lines)
        {
            sb.AppendLine(line);
        }
        sb.Append("~~~");
        return sb.ToString();
    }

    public string BuildAuditLog() =>
        $"ABOUT DIAGNOSTICS copied app_version={AppVersion} arch={Architecture} " +
        $"admin={IsAdministrator} remote_connected={RemoteConnected} " +
        $"remote_count={ConnectedRemoteCount} remote_model={RemoteModel} " +
        $"speech_model={SpeechModelStatus} etw={EtwCaptureStatus} " +
        $"bthport='{BthPortRegistryStatus}' save_failed={SettingsSaveFailed}";

    internal static string FormatByteSize(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes.Value;
        int unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }
        return unitIndex == 0
            ? $"{(long)value} B"
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[unitIndex]}");
    }
}
