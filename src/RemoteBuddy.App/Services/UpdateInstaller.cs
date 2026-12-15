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
    private const string UserAgent = "RemoteBuddy/1.0";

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
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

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
    /// 挂一条隐藏命令，等两秒后启动安装程序；本程序随即退出，把 exe 占位让出来。
    /// 用 ping 等而不是 timeout —— timeout 在无控制台的子进程里会因输入重定向直接失败。
    /// </summary>
    internal static void LaunchAndExit(string installerPath)
    {
        var start = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/c ping -n 3 127.0.0.1 >nul & start \"\" \"{installerPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        Process.Start(start)?.Dispose();
        AppLogger.Info("已安排退出并启动安装程序", "UpdateInstaller");

        if (Application.Current is { } app)
        {
            if (app.MainWindow is Views.MainWindow mainWindow) mainWindow.IsExplicitExit = true;
            app.Dispatcher.BeginInvoke(() => app.Shutdown());
        }
    }
}
