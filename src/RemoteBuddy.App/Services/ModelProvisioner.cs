// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 语音识别模型的按需下载。
///
/// 模型约 167MB，比程序本体还大，塞进安装包会把包撑到 190MB 以上。
/// 现在包里不带模型，首次运行时从魔搭直接按文件下回来，之后完全离线。
///
/// 选择按文件直下而不是下一个压缩包，有三个理由：
/// 1. 魔搭的直链支持 Range，断在 90% 也能接着下，不用从头再来；
/// 2. 单个文件最大 161MB，不需要切分，用户也不用懂什么「合并分卷」；
/// 3. 少一步解压，装完就能用。
/// </summary>
public static class ModelProvisioner
{
    /// <summary>模型目录名。改模型版本时只改这一处。</summary>
    public const string ModelFolderName =
        "sherpa-onnx-x-asr-zipformer-transducer-zh-en-punct-int8-2026-06-03";

    /// <summary>
    /// 下载源。魔搭的 resolve 直链，浏览器打开就是文件本身，不需要登录。
    /// 换镜像只需要改这一行。
    /// </summary>
    private const string RepositoryBase =
        "https://modelscope.cn/models/mogenle/" + ModelFolderName + "/resolve/master/";

    /// <summary>
    /// 必需文件、准确字节数与 SHA-256。
    ///
    /// 字节数只能防「下到一半断掉」，防不住「大小刚好、内容被换掉」——
    /// 模型会被 sherpa-onnx 直接加载进一个以管理员权限运行的进程，
    /// 所以下载完必须逐个核对哈希，不符就当没下过。
    ///
    /// 哈希的来历：本机已安装的模型与从魔搭重新下载的一份逐文件比对一致，
    /// 两条独立路径互相印证后才写进这里。换模型版本时哈希要一起重算。
    /// </summary>
    // 下面数组里的 64 位十六进制串是模型文件的 SHA-256 完整性白名单，不是密钥。
    // 静态扫描把哈希误报成硬编码密钥（DS173237），在每行末尾按行忽略，不影响校验逻辑。
    private static readonly (string Name, long Bytes, string Sha256)[] Files =
    [
        ("encoder-epoch-99-avg-1.int8.onnx", 161_015_713, "7f6aa62056efd8af9da13e0faa81cd3f284d2fb2e3b63de56fd2dfd3450910dc"), // DevSkim: ignore DS173237
        ("decoder-epoch-99-avg-1.onnx", 11_309_084, "72f47405d3c1033bebccbef82f90071e7b4ba3e71b9c986f2b74244b25723aed"), // DevSkim: ignore DS173237
        ("joiner-epoch-99-avg-1.int8.onnx", 2_581_422, "aedb7fa697b2ab43f20499826fff7c997eea7d67db77be97769aeeeb726e63b3"), // DevSkim: ignore DS173237
        ("bpe.model", 119_265, "f87a38025a5fdd1e4e9591f6a44bb81295097ce0b80df6f4ab9f44e52c64ca5f"), // DevSkim: ignore DS173237
        ("tokens.txt", 58_806, "b818a60878b9aae978cbb8ad594acbd403d76d1af2e31ef4197c84e2dbdba27c"), // DevSkim: ignore DS173237
    ];

    public static string ModelRoot => Path.Combine(AppContext.BaseDirectory, "models");

    public static string ModelDirectory => Path.Combine(ModelRoot, ModelFolderName);

    public static long TotalBytes => Files.Sum(f => f.Bytes);

    /// <summary>测试用：核对用的文件清单。</summary>
    internal static IReadOnlyList<(string Name, long Bytes)> RequiredFiles =>
        Files.Select(f => (f.Name, f.Bytes)).ToArray();

    /// <summary>测试用：文件名 → 期望 SHA-256。</summary>
    internal static IReadOnlyDictionary<string, string> RequiredHashes =>
        Files.ToDictionary(f => f.Name, f => f.Sha256);

    /// <summary>
    /// 逐文件核对 SHA-256，对不上返回一句中文原因，全对返回 null。
    /// 供下载后的校验与「重新校验已装模型」共用。
    /// </summary>
    internal static string? IntegrityReason(string directory)
    {
        foreach ((string name, long bytes, string expected) in Files)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) return $"缺少 {name}";
            if (new FileInfo(path).Length != bytes) return $"{name} 不完整";

            string? reason = VerifyFile(path, name, expected);
            if (reason is not null) return reason;
        }
        return null;
    }

    /// <summary>核对已装好的模型。给界面「重新校验」和排查用，不在启动路径上跑。</summary>
    public static string? VerifyInstalledIntegrity() => IntegrityReason(ModelDirectory);

    /// <summary>模型是否齐了。体积对不上也算缺失 —— 下到一半断掉会留下小一号的文件。</summary>
    public static bool IsReady() => MissingReason() is null;

    /// <summary>返回缺什么，齐了返回 null。给界面和日志用。</summary>
    public static string? MissingReason() => MissingReason(ModelDirectory);

    /// <summary>
    /// 只查大小，不算哈希 —— 启动路径上跑，不能为 161MB 付出一秒多的哈希时间。
    /// 想要连内容一起核对，用 VerifyInstalledIntegrity()。
    /// </summary>
    internal static string? MissingReason(string directory)
    {
        foreach ((string name, long bytes, _) in Files)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) return $"缺少 {name}";
            if (new FileInfo(path).Length != bytes) return $"{name} 不完整";
        }
        return null;
    }

    private static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RemoteBuddy",
        "model-cache");

    /// <summary>
    /// 下载用的共享客户端。
    ///
    /// ⚠️ User-Agent 必须显式带上：魔搭前面的 Tengine 对没有 UA 的请求直接回 403。
    /// 浏览器和 curl 都自带 UA，所以命令行试得通、换到程序里就 403 —— 这个坑踩过一次，
    /// 报错长这样：Response status code does not indicate success: 403 (Forbidden)。
    /// </summary>
    internal static HttpClient Client => SharedHttpClient.Instance;

    /// <summary>
    /// 下载并把模型装进程序目录。成功返回 null，失败返回一句给用户看的话。
    ///
    /// 每个文件先下到缓存目录，大小核对无误才搬进程序目录。
    /// 中途取消或断网，已下好的部分留在缓存里，下次接着下。
    /// </summary>
    public static async Task<string?> InstallAsync(
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        string cache = CacheRoot;
        try
        {
            Directory.CreateDirectory(cache);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法创建模型缓存目录", ex, "Model");
            return "建不了缓存目录，检查一下磁盘权限。";
        }

        long total = TotalBytes;
        long done = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var pending = new List<(string Name, string Cached)>(Files.Length);

        HttpClient http = Client;

        foreach ((string name, long bytes, string sha256) in Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string target = Path.Combine(ModelDirectory, name);
            if (File.Exists(target) && new FileInfo(target).Length == bytes)
            {
                // 上一个文件已经有了，只补缺的。
                // 这里不重算哈希：161MB 算一遍要一秒多，会把「补一个缺文件」拖成卡顿。
                // 想要彻底核对，走 VerifyInstalledIntegrity()。
                done += bytes;
                progress?.Report(new ModelDownloadProgress(done, total, Speed(clock, done)));
                continue;
            }

            string cached = Path.Combine(cache, name + ".part");
            pending.Add((name, cached));

            long before = done;
            try
            {
                await DownloadFileAsync(
                    http,
                    RepositoryBase + name,
                    cached,
                    bytes,
                    loaded => progress?.Report(new ModelDownloadProgress(
                        before + loaded, total, Speed(clock, before + loaded))),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"模型文件 {name} 下载失败", ex, "Model");

                // 状态码写进界面文字里：只看「检查网络」没人知道是服务端拒了。
                if (ex is HttpRequestException { StatusCode: { } status })
                    return $"服务器拒绝了下载（HTTP {(int)status}），过一会儿再试。";

                return "下载中断。检查一下网络，或者稍后再试 —— 已经下的部分会保留，重试接着下。";
            }

            long actual = new FileInfo(cached).Length;
            if (actual != bytes)
            {
                AppLogger.Warn($"模型文件 {name} 大小不符：期望 {bytes}，实际 {actual}", "Model");
                // 尺寸不对的缓存没有价值，删掉免得下次继续在坏文件上续传。
                TryDelete(cached);
                return "下载到的文件不完整，重试一次。";
            }

            // 大小对了不等于内容对：换掉一个同尺寸的文件，字节数查不出来。
            // 搬进程序目录之前核对哈希，不符就删掉重来 —— 绝不带着可疑文件往下走。
            string? hashReason = VerifyFile(cached, name, sha256);
            if (hashReason is not null)
            {
                TryDelete(cached);
                return hashReason;
            }

            done = before + bytes;
            progress?.Report(new ModelDownloadProgress(done, total, Speed(clock, done)));
        }

        try
        {
            Directory.CreateDirectory(ModelDirectory);
            foreach ((string name, string cached) in pending)
                File.Move(cached, Path.Combine(ModelDirectory, name), overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("把模型装进程序目录失败", ex, "Model");
            return "模型装不进程序目录。装在 Program Files 时可能需要以管理员身份运行。";
        }

        AppLogger.Info($"语音模型已就位：{ModelDirectory}", "Model");
        progress?.Report(new ModelDownloadProgress(total, total, 0));
        return null;
    }

    /// <summary>
    /// 下一个文件，支持续传：缓存里已有的字节不重下。
    /// </summary>
    private static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string path,
        long expectedBytes,
        Action<long> reportProgress,
        CancellationToken cancellationToken)
    {
        long have = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (have > expectedBytes)
        {
            // 缓存比目标还大，只可能是上一版的残留，从头来。
            TryDelete(path);
            have = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);

        using HttpResponseMessage response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        // 206 是「接着给」，200 是「从头给」。后者说明服务端不吃 Range，得覆盖写。
        if (have > 0 && response.StatusCode == System.Net.HttpStatusCode.OK) have = 0;
        response.EnsureSuccessStatusCode();

        await using Stream remote = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream local = new(
            path, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);

        byte[] buffer = new byte[81920];
        long lastReport = local.Length;
        long reported = local.Length;
        reportProgress(reported);

        while (true)
        {
            int read = await remote.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

            // 每半兆刷一次进度：太密会把界面线程压住，太稀进度条像卡死。
            if (local.Length - lastReport >= 512 * 1024)
            {
                lastReport = local.Length;
                reportProgress(local.Length);
            }
        }
        reportProgress(local.Length);
    }

    private static double Speed(System.Diagnostics.Stopwatch clock, long bytes)
    {
        double seconds = clock.Elapsed.TotalSeconds;
        return seconds <= 0.2 ? 0 : bytes / seconds;
    }

    /// <summary>
    /// 核对单个文件的 SHA-256。对得上返回 null，对不上返回一句给用户看的话。
    /// </summary>
    private static string? VerifyFile(string path, string name, string expected)
    {
        string actual;
        try
        {
            using var stream = File.OpenRead(path);
            actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            AppLogger.Error($"读取刚下好的模型文件 {name} 失败，无法核对完整性", ex, "Model");
            return $"{name} 读不出来，重试一次。";
        }

        if (CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actual),
                Encoding.ASCII.GetBytes(expected)))
        {
            return null;
        }

        AppLogger.Error($"模型文件 {name} 哈希不符：期望 {expected}，实际 {actual}", null, "Model");
        return $"{name} 校验不通过，已丢弃。可能是下载源被改动过，换个网络再试。";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉不影响流程，下次覆盖写就是了。
        }
    }
}

/// <summary>下载进度：已下载字节、总字节、瞬时速度（字节/秒）。</summary>
public readonly record struct ModelDownloadProgress(long DownloadedBytes, long TotalBytes, double BytesPerSecond);
