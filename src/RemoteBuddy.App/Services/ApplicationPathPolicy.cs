// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 自定义应用与按应用映射保存路径时的校验。程序以管理员身份运行，配置里写下的
/// 路径之后会被直接按程序启动，所以保存前先确认是完整路径、是 .exe 程序文件、
/// 且文件确实存在；启动时 WindowsApplicationLauncher 还会再查一遍兜底。
/// 应用商店应用的文件在 WindowsApps 下，普通权限查不到，这类路径或带应用标识的
/// 条目只校验格式与扩展名，运行时按应用标识由系统拉起。
/// </summary>
internal static class ApplicationPathPolicy
{
    internal static bool IsWindowsAppsPath(string path) =>
        path.Replace('/', '\\').Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>返回 null 表示通过，否则是一句给用户看的中文原因。</summary>
    internal static string? Validate(string? executablePath, string? applicationUserModelId = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return "请选择要打开的程序文件。";

        string path = executablePath.Trim();
        if (!Path.IsPathFullyQualified(path))
            return "应用路径必须是完整路径，请重新选择程序文件。";
        if (Directory.Exists(path))
            return "所选的是文件夹，请选择 .exe 程序文件。";
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            return "只能选择 .exe 可执行文件，不能选脚本。";

        bool packaged = !string.IsNullOrWhiteSpace(applicationUserModelId) || IsWindowsAppsPath(path);
        if (!packaged && !File.Exists(path))
            return "找不到所选程序文件，请确认它还在原位置后再选一次。";

        return null;
    }
}
