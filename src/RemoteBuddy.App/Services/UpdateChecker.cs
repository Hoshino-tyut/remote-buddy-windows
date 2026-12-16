// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 一个更新镜像。三家都用 Gitee 那套 v5 结构，同一段解析代码通吃。
/// </summary>
internal sealed record UpdateSource(string Id, string Label, string ApiUrl, string HomeUrl);

/// <summary>单个镜像的探测结果。失败也留一条，用户看得到哪家出了问题。</summary>
internal sealed record UpdateProbe(
    UpdateSource Source,
    bool Ok,
    long ElapsedMs,
    string? Tag,
    string? BinaryUrl,
    string? ReleasePage,
    string? Error,
    string? BinaryName = null,
    long? BinarySize = null,
    string? ChecksumsUrl = null);

internal sealed record UpdateCheckResult(
    string CurrentVersion,
    string? LatestVersion,
    bool HasUpdate,
    string? VersionSourceLabel,
    long VersionLatencyMs,
    string? DownloadUrl,
    string? DownloadSourceLabel,
    IReadOnlyList<UpdateProbe> Probes,
    string? FailureMessage,
    string? DownloadName = null,
    long? DownloadBytes = null,
    string? DownloadChecksumsUrl = null);

/// <summary>
/// 检测更新：三个镜像同时问，谁先答上来用谁的。
///
/// 为什么并发问而不是按顺序试：三次握手＋TLS 在跨境线路上各要几百毫秒，
/// 串行试三家最坏要等十几秒，用户会以为点了没反应。并发只花最慢那家的时间。
///
/// 为什么只发一个请求：测速和取版本号合成一次，省掉一轮往返。
/// </summary>
internal static class UpdateChecker
{
    private static readonly TimeSpan PerSourceTimeout = TimeSpan.FromSeconds(6);

    /// <summary>⚠️ GitCode 的账号段是大写 DIMONVIC，和另外两家不是同一个字符串。</summary>
    internal static readonly IReadOnlyList<UpdateSource> Sources =
    [
        new("gitee", "Gitee",
            "https://gitee.com/api/v5/repos/dimonwei/remote-buddy-windows/releases/latest",
            "https://gitee.com/dimonwei/remote-buddy-windows"),
        new("github", "GitHub",
            "https://api.github.com/repos/dimonwei/remote-buddy-windows/releases/latest",
            "https://github.com/dimonwei/remote-buddy-windows"),
        new("gitcode", "GitCode",
            "https://gitcode.com/api/v5/repos/DIMONVIC/remote-buddy-windows/releases/latest",
            "https://gitcode.com/DIMONVIC/remote-buddy-windows"),
    ];

    /// <summary>
    /// 三家同时问，谁先答上来用谁的。
    /// </summary>
    internal static async Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken ct)
    {
        HttpClient http = SharedHttpClient.Instance;
        var tasks = Sources.Select(src => ProbeAsync(http, src, ct)).ToArray();
        UpdateProbe[] probes = await Task.WhenAll(tasks).ConfigureAwait(false);

        return Summarize(currentVersion, probes);
    }

    private static async Task<UpdateProbe> ProbeAsync(HttpClient http, UpdateSource source, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PerSourceTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.ApiUrl);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);
            clock.Stop();

            if (!response.IsSuccessStatusCode)
            {
                return Failed(source, clock.ElapsedMilliseconds, $"HTTP {(int)response.StatusCode}");
            }

            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var release = ReleaseParser.Parse(body, source.HomeUrl);
            if (release is null)
            {
                return Failed(source, clock.ElapsedMilliseconds, "返回内容看不懂");
            }

            return new UpdateProbe(source, true, clock.ElapsedMilliseconds,
                release.Tag, release.BinaryUrl, release.PageUrl, null,
                release.BinaryName, release.BinarySize, release.ChecksumsUrl);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            clock.Stop();
            return Failed(source, clock.ElapsedMilliseconds, "超时");
        }
        catch (Exception ex)
        {
            clock.Stop();
            return Failed(source, clock.ElapsedMilliseconds, ex.Message);
        }
    }

    private static UpdateProbe Failed(UpdateSource source, long ms, string error) =>
        new(source, false, ms, null, null, null, error);

    /// <summary>
    /// 纯逻辑，不碰网络，测试直接喂数据。
    ///
    /// 版本号用最快那家；下载链接用「最快的、而且真放了安装包」那家。
    /// GitCode 只同步源码、不放安装包，所以取版本可能走 GitCode，下载还得回 Gitee。
    /// </summary>
    internal static UpdateCheckResult Summarize(string currentVersion, IReadOnlyList<UpdateProbe> probes)
    {
        var answered = probes
            .Where(p => p.Ok && !string.IsNullOrEmpty(p.Tag))
            .OrderBy(p => p.ElapsedMs)
            .ToList();
        // 优先选同时挂了安装包和校验清单的镜像；都没有清单时仍按最快的那家给下载链接，
        // 由下载流程发现缺少校验清单后停止自动安装。
        var downloadable = probes
            .Where(p => p.Ok && !string.IsNullOrEmpty(p.BinaryUrl))
            .OrderBy(p => string.IsNullOrEmpty(p.ChecksumsUrl) ? 1 : 0)
            .ThenBy(p => p.ElapsedMs)
            .ToList();

        if (answered.Count == 0)
        {
            return new UpdateCheckResult(currentVersion, null, false, null, 0, null, null,
                probes, "三个仓库都没连上，过会儿再试。");
        }

        var fastest = answered[0];
        string latest = fastest.Tag!;
        bool hasUpdate = UpdateVersion.Compare(latest, currentVersion) > 0;
        var download = downloadable.FirstOrDefault();

        return new UpdateCheckResult(
            currentVersion,
            latest,
            hasUpdate,
            fastest.Source.Label,
            fastest.ElapsedMs,
            download?.BinaryUrl,
            download?.Source.Label,
            probes,
            null,
            download?.BinaryName,
            download?.BinarySize,
            download?.ChecksumsUrl);
    }
}

/// <summary>发行版 JSON 的解析。三家字段名一致，差异只在 GitCode 没有 html_url。</summary>
internal static class ReleaseParser
{
    internal sealed record Release(
        string Tag,
        string? BinaryUrl,
        string? PageUrl,
        string? BinaryName = null,
        long? BinarySize = null,
        string? ChecksumsUrl = null);

    private sealed record BinaryAsset(string Url, string Name, long? Size);

    /// <summary>发布件的文件名固定这么起，源码归档（v26.12.10.43.zip 之类）不算。</summary>
    private const string BinaryPrefix = "RemoteBuddy-";

    internal static Release? Parse(string json, string homeUrl)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("tag_name", out var tagElement)) return null;

            string? tag = tagElement.GetString();
            if (string.IsNullOrWhiteSpace(tag)) return null;
            tag = tag.Trim();

            string? page = root.TryGetProperty("html_url", out var html) ? html.GetString() : null;
            page ??= homeUrl.TrimEnd('/') + "/releases/tag/" + tag;

            var (binary, checksumsUrl) = PickAssets(root);
            return new Release(tag, binary?.Url, page, binary?.Name, binary?.Size, checksumsUrl);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 优先安装包，其次绿色版；同时找出同一次发行版里的校验清单附件。
    /// GitHub 上两者都有，Gitee 也有，GitCode 只有源码归档。
    /// </summary>
    private static (BinaryAsset? Binary, string? ChecksumsUrl) PickAssets(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        BinaryAsset? setup = null;
        BinaryAsset? portable = null;
        string? checksumsUrl = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) continue;
            if (!asset.TryGetProperty("name", out var nameElement)) continue;
            string? name = nameElement.GetString();
            if (string.IsNullOrEmpty(name)) continue;
            if (!asset.TryGetProperty("browser_download_url", out var urlElement)) continue;
            string? url = urlElement.GetString();
            if (string.IsNullOrEmpty(url)) continue;

            if (string.Equals(name, UpdateChecksum.ManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                checksumsUrl ??= url;
                continue;
            }

            if (!name.StartsWith(BinaryPrefix, StringComparison.Ordinal)) continue;

            long? size = null;
            if (asset.TryGetProperty("size", out var sizeElement) &&
                sizeElement.ValueKind == JsonValueKind.Number &&
                sizeElement.TryGetInt64(out long parsedSize) &&
                parsedSize > 0)
            {
                size = parsedSize;
            }

            if (name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                setup ??= new BinaryAsset(url, name, size);
            }
            else
            {
                portable ??= new BinaryAsset(url, name, size);
            }
        }

        return (setup ?? portable, checksumsUrl);
    }
}

/// <summary>版本号比较。格式是 v26.12.11.52 这种纯数字分段，段数可能不一样。</summary>
internal static class UpdateVersion
{
    internal static int[]? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];

        int cut = value.IndexOfAny(['+', '-']);
        if (cut >= 0) value = value[..cut];

        string[] parts = value.Split('.');
        var numbers = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return null;
            }
        }

        return numbers;
    }

    /// <summary>左边新返回正数。解析不了按相等处理 —— 宁可漏报，也不要拿乱码吓用户。</summary>
    internal static int Compare(string? left, string? right)
    {
        int[]? a = Parse(left);
        int[]? b = Parse(right);
        if (a is null || b is null) return 0;

        int length = Math.Max(a.Length, b.Length);
        for (int i = 0; i < length; i++)
        {
            int x = i < a.Length ? a[i] : 0;
            int y = i < b.Length ? b[i] : 0;
            if (x != y) return x < y ? -1 : 1;
        }

        return 0;
    }
}
