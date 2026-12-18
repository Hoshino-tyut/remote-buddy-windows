// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Text;
using Microsoft.Win32;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.Platform.Windows.Services;

/// <summary>
/// 开机自启。
///
/// 本程序要求管理员权限（读按键、写系统开关都要它）。如果沿用注册表的
/// Run 启动项，Windows 会在每次登录时把 UAC 确认框弹出来，很烦。
/// 所以这里改用「计划任务 + 最高权限」：任务本身以最高权限登记，
/// 登录时由系统直接拉起，不弹确认框。
///
/// 旧版本写过 Run 启动项，这里在开关时会顺手清掉，避免一次启动两个实例。
/// </summary>
public static class StartupService
{
    private const string TaskName = "RemoteBuddy";
    private const string LegacyRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LegacyRunValueName = "RemoteBuddy";

    /// <summary>计划任务当前是否存在（不管它指向哪个程序）。</summary>
    public static bool IsTaskRegistered()
    {
        try
        {
            return TryQueryTask(out _);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to query startup task presence: {ex.Message}", "StartupService");
            return false;
        }
    }

    /// <summary>
    /// 把「开机自启」对齐到想要的状态，已经符合就什么都不做。
    ///
    /// 需要有这个方法，是因为卸载程序会删掉计划任务，而配置留在用户目录。
    /// 重装之后就成了「界面说开着、系统里其实没有」：既不自动启动，点开关
    /// 也只是在「关」上失败一次（删一个不存在的任务），然后被拨回「开」。
    /// </summary>
    public static bool EnsureLaunchAtStartup(bool enable, bool silentStartup = true)
    {
        try
        {
            if (enable)
            {
                // 任务在、指向当前 exe，且启动参数（静默/显示主窗口）一致，才算已经登记好。
                return IsLaunchAtStartupEnabled(silentStartup) || SetLaunchAtStartup(true, silentStartup);
            }

            // 关的时候任务本来就不在：语义已经达成，别把 schtasks 的
            // 「系统找不到指定的文件」当成失败。
            if (!IsTaskRegistered())
            {
                RemoveLegacyRunValue();
                return true;
            }

            return SetLaunchAtStartup(false);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to reconcile startup task: {ex.Message}", ex, "StartupService");
            return false;
        }
    }

    public static bool IsLaunchAtStartupEnabled(bool? silentStartup = null)
    {
        try
        {
            if (!TryQueryTask(out string xml))
            {
                return false;
            }

            // 任务存在，还要确认它指向的就是当前这个 exe，
            // 否则等于「登记的是别的版本」，开关应该显示为关闭。
            string? currentExe = CurrentExecutablePath();
            if (!string.IsNullOrEmpty(currentExe))
            {
                string? registeredExe = ExtractTaskCommand(xml);
                if (!string.IsNullOrEmpty(registeredExe))
                {
                    bool sameExe;
                    try
                    {
                        sameExe = string.Equals(
                            Path.GetFullPath(registeredExe),
                            Path.GetFullPath(currentExe),
                            StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        sameExe = string.Equals(registeredExe, currentExe, StringComparison.OrdinalIgnoreCase);
                    }
                    if (!sameExe) return false;
                }
            }

            if (silentStartup is { } wantSilent)
            {
                return HasMinimizedArgument(ExtractTaskArguments(xml)) == wantSilent;
            }

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to query startup task: {ex.Message}", "StartupService");
            return false;
        }
    }

    public static bool SetLaunchAtStartup(bool enable, bool silentStartup = true)
    {
        try
        {
            if (enable)
            {
                string? exePath = CurrentExecutablePath();
                if (string.IsNullOrEmpty(exePath))
                {
                    AppLogger.Error("Cannot register startup: executable path is unknown", null, "StartupService");
                    return false;
                }

                if (!TryCreateTask(exePath, silentStartup))
                {
                    return false;
                }

                // 清掉旧版本遗留的 Run 启动项，否则登录时会启动两次。
                RemoveLegacyRunValue();
                AppLogger.Info($"Registered startup task for '{exePath}' (silent={silentStartup})", "StartupService");
                return true;
            }

            bool deleted = TryDeleteTask(out bool wasPresent);
            RemoveLegacyRunValue();
            if (deleted)
            {
                AppLogger.Info(
                    wasPresent ? "Removed startup task" : "Startup task was not registered",
                    "StartupService");
            }

            return deleted;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to update startup task: {ex.Message}", ex, "StartupService");
            return false;
        }
    }

    private static string? CurrentExecutablePath() =>
        Environment.ProcessPath
        ?? Process.GetCurrentProcess().MainModule?.FileName
        ?? Path.Combine(AppContext.BaseDirectory, "RemoteBuddy.App.exe");

    internal static string BuildTaskXml(string exePath, bool silentStartup = true)
    {
        string user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        string argumentsElement = silentStartup ? "\n      <Arguments>--minimized</Arguments>" : string.Empty;
        return $"""
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>遥控搭子（Remote Buddy）开机自动启动</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{SecurityElement.Escape(user)}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>{SecurityElement.Escape(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>3</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>{argumentsElement}
    </Exec>
  </Actions>
</Task>
""";
    }

    private static bool TryCreateTask(string exePath, bool silentStartup = true)
    {
        string xmlPath = Path.Combine(Path.GetTempPath(), $"remotebuddy-task-{Guid.NewGuid():N}.xml");
        try
        {
            // schtasks 只认 UTF-16（带 BOM）的 XML 文件。
            File.WriteAllText(xmlPath, BuildTaskXml(exePath, silentStartup), new UnicodeEncoding(false, true));

            var (exitCode, output) = SchtasksRunner($"/create /tn \"{TaskName}\" /xml \"{xmlPath}\" /f");
            if (exitCode != 0)
            {
                AppLogger.Error($"schtasks create failed (exit {exitCode}): {output}", null, "StartupService");
                return false;
            }

            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(xmlPath)) File.Delete(xmlPath);
            }
            catch
            {
                // 临时文件删不掉不影响功能。
            }
        }
    }

    private static bool TryQueryTask(out string xml)
    {
        xml = string.Empty;
        var (exitCode, output) = SchtasksRunner($"/query /tn \"{TaskName}\" /xml");
        if (exitCode != 0) return false;

        xml = output;
        return true;
    }

    private static bool TryDeleteTask(out bool wasPresent)
    {
        // 先查再删。任务本来就不存在时，schtasks /delete 会以「系统找不到指定的文件」
        // 退出非 0 —— 那不是失败。当成失败处理的话，界面会把开关拨回「开」，
        // 用户就再也关不掉这个开关（卸载重装后正是这个状态）。
        wasPresent = TryQueryTask(out _);
        if (!wasPresent) return true;

        var (exitCode, output) = SchtasksRunner($"/delete /tn \"{TaskName}\" /f");
        if (exitCode != 0)
        {
            AppLogger.Error($"schtasks delete failed (exit {exitCode}): {output}", null, "StartupService");
            return false;
        }

        return true;
    }

    /// <summary>
    /// 调用 schtasks 的唯一出口。测试里换成假实现，避免真去动系统计划任务。
    /// </summary>
    internal static Func<string, (int ExitCode, string Output)> SchtasksRunner { get; set; } = RunSchtasks;

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        if (process == null) return (-1, "无法启动 schtasks");

        // 按字节读再识别编码：schtasks /xml 可能输出 UTF-16（带 BOM），
        // 而 /create 的报错信息走控制台代码页（中文 Windows 是 GBK）。
        // 写死任何一种编码都会把另一种读成乱码。
        // 两个流必须并发读，否则管道缓冲写满会互相卡死。
        var stdoutTask = Task.Run(() => ReadAllBytes(process.StandardOutput.BaseStream));
        var stderrTask = Task.Run(() => ReadAllBytes(process.StandardError.BaseStream));

        process.WaitForExit(15000);

        string stdout = Decode(stdoutTask.GetAwaiter().GetResult());
        string stderr = Decode(stderrTask.GetAwaiter().GetResult());

        int code = process.HasExited ? process.ExitCode : -1;
        string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout} {stderr}".Trim();
        return (code, combined);
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return string.Empty;

        // UTF-16 LE / BE 的 BOM
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        // UTF-8 BOM
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        // 没有 BOM：先按控制台代码页猜（schtasks 的常规行为）。
        // XML 里出现大量 0x00 则是无 BOM 的 UTF-16。
        int nulCount = 0;
        int probe = Math.Min(bytes.Length, 256);
        for (int i = 0; i < probe; i++)
        {
            if (bytes[i] == 0) nulCount++;
        }

        if (nulCount > probe / 4)
        {
            return Encoding.Unicode.GetString(bytes);
        }

        return Encoding.Default.GetString(bytes);
    }

    private static void RemoveLegacyRunValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(LegacyRunKeyPath, writable: true);
            if (key?.GetValue(LegacyRunValueName) != null)
            {
                key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
                AppLogger.Info("Removed legacy Run startup value", "StartupService");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to remove legacy Run value: {ex.Message}", "StartupService");
        }
    }

    /// <summary>
    /// 从计划任务的 XML 里取出可执行文件路径。
    /// schtasks 输出的是带实体转义的 XML，先反转义再比较。
    /// </summary>
    internal static string? ExtractTaskCommand(string? taskXml)
    {
        if (string.IsNullOrWhiteSpace(taskXml)) return null;

        int open = taskXml.IndexOf("<Command>", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return null;
        open += "<Command>".Length;

        int close = taskXml.IndexOf("</Command>", open, StringComparison.OrdinalIgnoreCase);
        if (close < 0) return null;

        string raw = taskXml[open..close].Trim();
        return raw.Length == 0 ? null : UnescapeXml(raw);
    }

    internal static string? ExtractTaskArguments(string? taskXml)
    {
        if (string.IsNullOrWhiteSpace(taskXml)) return null;

        int open = taskXml.IndexOf("<Arguments>", StringComparison.OrdinalIgnoreCase);
        if (open < 0) return null;
        open += "<Arguments>".Length;

        int close = taskXml.IndexOf("</Arguments>", open, StringComparison.OrdinalIgnoreCase);
        if (close < 0) return null;

        string raw = taskXml[open..close].Trim();
        return raw.Length == 0 ? null : UnescapeXml(raw);
    }

    internal static bool HasMinimizedArgument(string? arguments) =>
        !string.IsNullOrWhiteSpace(arguments) &&
        arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 反转义 XML 预定义实体。路径里可能出现 &amp; 之类，转义后直接比会不相等。
    /// </summary>
    internal static string UnescapeXml(string value)
    {
        if (value.IndexOf('&') < 0) return value;

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '&')
            {
                sb.Append(value[i]);
                continue;
            }

            int semi = value.IndexOf(';', i + 1);
            if (semi < 0)
            {
                sb.Append(value[i]);
                continue;
            }

            string entity = value[(i + 1)..semi];
            string? decoded = entity switch
            {
                "amp" => "&",
                "lt" => "<",
                "gt" => ">",
                "quot" => "\"",
                "apos" => "'",
                _ => null
            };

            if (decoded == null && entity.StartsWith("#", StringComparison.Ordinal))
            {
                bool hex = entity.Length > 1 && (entity[1] == 'x' || entity[1] == 'X');
                string digits = hex ? entity[2..] : entity[1..];
                if (int.TryParse(hex ? digits : digits, hex ? NumberStyles.HexNumber : NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int codePoint) && codePoint > 0 && codePoint <= 0x10FFFF)
                {
                    decoded = char.ConvertFromUtf32(codePoint);
                }
            }

            if (decoded == null)
            {
                sb.Append(value[i]);
                continue;
            }

            sb.Append(decoded);
            i = semi;
        }

        return sb.ToString();
    }
}
