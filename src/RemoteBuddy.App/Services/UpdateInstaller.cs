// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 新版本安装包的下载与启动安装。检测逻辑在 UpdateChecker，这里只管
/// 把安装包下到用户目录，再让当前程序退干净，由后台命令把安装程序拉起来。
/// </summary>
internal static class UpdateInstaller
{
    /// <summary>退出前留两秒，让当前进程来得及释放安装包与程序目录里的文件。</summary>
    internal static readonly TimeSpan InstallerLaunchDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 下载好的安装包放在用户目录，不塞临时目录：临时文件被清理掉也不必重下，
    /// 同名文件下次下载直接覆盖。
    /// </summary>
    internal static string DownloadDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RemoteBuddy",
        "updates");

    /// <summary>
    /// 流式下载到 <paramref name="targetPath"/>，中途写 .part 临时文件，完整收完才改名。
    /// 返回实际收到的字节数，调用方拿它和发行版给的包大小核对。
    /// </summary>
    internal static async Task<long> DownloadAsync(
        string url, string targetPath, IProgress<int>? progress, CancellationToken ct)
    {
        string? directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            // 往年版本留下的旧安装包顺手清掉，免得每次更新都在用户目录多占几十兆。
            try
            {
                string targetFull = Path.GetFullPath(targetPath);
                foreach (string old in Directory.EnumerateFiles(directory, "RemoteBuddy-*"))
                {
                    if (string.Equals(Path.GetFullPath(old), targetFull, StringComparison.OrdinalIgnoreCase)) continue;
                    try { File.Delete(old); } catch { /* 正在被占用的旧包留着 */ }
                }
            }
            catch
            {
                // 清理路径：旧包清不掉不影响下载
            }
        }

        string partPath = targetPath + ".part";
        HttpClient http = SharedHttpClient.Instance;

        try
        {
            using var response = await http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? total = response.Content.Headers.ContentLength;
            long received = 0;

            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(
                partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total is > 0)
                    {
                        progress?.Report((int)Math.Clamp(received * 100 / total.Value, 0, 100));
                    }
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            progress?.Report(100);
            return received;
        }
        catch
        {
            try
            {
                if (File.Exists(partPath)) File.Delete(partPath);
            }
            catch
            {
                // 清理路径：残留的 .part 下次下载会被覆盖
            }
            throw;
        }
    }

    /// <summary>
    /// 安排一个前台线程，等两秒后直接用 ShellExecute 启动安装程序；本程序随即退出，
    /// 把 exe 占位让出来。线程不是后台线程，所以主程序退出后进程会等它把安装程序
    /// 拉起来再结束；整个流程不再经过 cmd.exe，安装包路径不会被当作命令行文本解析。
    /// </summary>
    internal static void LaunchAndExit(string installerPath)
    {
        ScheduleInstallerLaunch(installerPath, InstallerLaunchDelay);
        AppLogger.Info("已安排退出并启动安装程序", "UpdateInstaller");

        if (Application.Current is { } app)
        {
            if (app.MainWindow is Views.MainWindow mainWindow) mainWindow.IsExplicitExit = true;
            app.Dispatcher.BeginInvoke(() => app.Shutdown());
        }
    }

    /// <summary>
    /// 延时后启动安装程序。启动动作抽成参数，测试时传记录用的回调，不真的拉起进程。
    /// </summary>
    internal static void ScheduleInstallerLaunch(
        string installerPath,
        TimeSpan delay,
        Action<ProcessStartInfo>? startProcess = null)
    {
        startProcess ??= static info => Process.Start(info)?.Dispose();
        var thread = new Thread(() =>
        {
            Thread.Sleep(delay);
            try
            {
                startProcess(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                // 主程序这时已经退出，界面没处提示；只留一行日志，线程结束进程即正常收尾。
                AppLogger.Warn($"启动安装程序失败：{ex.Message}", "UpdateInstaller");
            }
        })
        {
            IsBackground = false,
            Name = "安装程序启动",
        };
        thread.Start();
    }
}
