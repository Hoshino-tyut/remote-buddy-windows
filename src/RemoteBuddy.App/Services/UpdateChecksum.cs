// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 更新安装包的完整性核对。发行版会把安装包和绿色版的 SHA-256 一起写成
/// SHA256SUMS.txt 挂成发行版附件，程序下载完安装包、拉起安装程序之前先算一遍
/// 实际文件的哈希，再和清单里同名文件那一行比对；对不上就不启动安装。
/// </summary>
internal static class UpdateChecksum
{
    /// <summary>校验清单附件名，与 scripts/make-checksums.ps1 生成的文件名一致。</summary>
    internal const string ManifestFileName = "SHA256SUMS.txt";

    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 从清单文本里取指定文件的期望哈希（小写 64 位十六进制）。
    /// 行格式与 sha256sum 输出一致：「64 位哈希 + 空白 + 文件名」，文件名前的 "*" 二进制标记忽略；
    /// 找不到该文件或这一行格式不对时返回 null。
    /// </summary>
    internal static string? FindExpectedHash(string? manifest, string fileName)
    {
        if (string.IsNullOrWhiteSpace(manifest) || string.IsNullOrWhiteSpace(fileName)) return null;

        foreach (string rawLine in manifest.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            int split = line.IndexOfAny([' ', '\t']);
            if (split <= 0) continue;

            string hash = line[..split];
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit)) continue;

            string name = line[split..].TrimStart();
            if (name.StartsWith('*')) name = name[1..];
            name = name.Replace('\\', '/');
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name[(slash + 1)..];

            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }

        return null;
    }

    /// <summary>算一个文件的 SHA-256，返回小写 64 位十六进制（与清单格式一致）。</summary>
    internal static async Task<string> ComputeFileHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>下载校验清单文本；走共享客户端，只给这一小段请求设 15 秒上限。</summary>
    internal static async Task<string> DownloadManifestAsync(string url, CancellationToken ct)
    {
        HttpClient http = SharedHttpClient.Instance;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ManifestTimeout);
        return await http.GetStringAsync(url, timeout.Token).ConfigureAwait(false);
    }
}
