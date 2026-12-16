// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Net.Http;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 整个程序共用的 HTTP 客户端。检测更新、下载安装包、下载模型的请求都走这一个
/// 实例，连接可以复用，不用每次调用都新建客户端。
/// 客户端自身的超时设为无限：各请求由调用方的取消令牌控制等待上限，
/// 避免同一客户端上不同请求的超时规则互相干扰。
/// </summary>
internal static class SharedHttpClient
{
    /// <summary>
    /// User-Agent 必须显式带上：魔搭前面的网关对没有 UA 的请求直接回 403，
    /// 浏览器和 curl 都自带 UA，只有程序内请求会中招。
    /// </summary>
    private const string UserAgent = "RemoteBuddy/1.0";

    internal static HttpClient Instance { get; } = Create();

    private static HttpClient Create()
    {
        var handler = new SocketsHttpHandler
        {
            // 静态客户端不会随着域名解析变化自动换连接，定期回收连接让 DNS 重新解析。
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }
}
