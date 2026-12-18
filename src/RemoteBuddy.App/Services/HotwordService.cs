// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 语音热词清单的读写。
///
/// 清单认的是**用户配置目录**里的那份：<c>%APPDATA%\RemoteBuddy\hotwords.txt</c>。
/// 不认安装目录 —— 安装目录里的同名文件是随包发出去的模板，升级时整个目录会被
/// 替换掉，用户自己填的术语一升级就没了（上一版就是这么丢的）。
/// 首次运行时把模板抄一份到用户目录；之后只读用户目录这一份，模板再也不碰。
///
/// 清单本身只是纯文本：每行一个词，空行和 # 开头的行忽略。改完点界面上的
/// 「重新加载」就能立刻生效，不用重启程序。
/// </summary>
public static class HotwordService
{
    public const string FileName = "hotwords.txt";

    /// <summary>引擎建议的上限。超过这个数，热词之间会互相干扰，反而更容易认错。</summary>
    public const int RecommendedLimit = 50;

    /// <summary>测试用的目录覆盖；正常运行时为 null，走真实的用户配置目录。</summary>
    internal static string? DirectoryOverride { get; set; }

    /// <summary>测试用的模板路径覆盖；正常运行时为 null，走安装目录。</summary>
    internal static string? TemplateOverride { get; set; }

    /// <summary>用户自己的清单。这是唯一会被读取、被编辑的那一份。</summary>
    public static string UserFilePath => Path.Combine(ResolveDirectory(), FileName);

    /// <summary>随包发的模板，只在用户清单不存在时抄一次。</summary>
    public static string TemplatePath =>
        TemplateOverride ?? Path.Combine(AppContext.BaseDirectory, FileName);

    private static string ResolveDirectory()
    {
        if (!string.IsNullOrEmpty(DirectoryOverride)) return DirectoryOverride;

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "RemoteBuddy");
    }

    /// <summary>
    /// 读热词清单。用户清单不存在时先从模板抄一份；模板也不在（比如用户把文件删了）
    /// 就返回空列表——识别照常工作，只是没有提权。
    /// </summary>
    public static IReadOnlyList<string> Load()
    {
        string path = UserFilePath;

        try
        {
            if (!File.Exists(path))
            {
                SeedFromTemplate(path);
            }

            if (!File.Exists(path))
            {
                AppLogger.Info("没有热词清单，本次不启用热词", "Hotwords");
                return [];
            }

            var words = Parse(File.ReadAllLines(path));
            AppLogger.Info($"热词清单：{path}，{words.Count} 个词", "Hotwords");
            return words;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"读热词清单失败：{path}", ex, "Hotwords");
            return [];
        }
    }

    /// <summary>当前生效几个词。界面刷新时会被调到，所以只读文件、不做别的。</summary>
    public static int CountWords()
    {
        try
        {
            string path = UserFilePath;
            if (!File.Exists(path)) return 0;
            return Parse(File.ReadAllLines(path)).Count;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 清单文件的「版本戳」：修改时间与字节数拼成一个数。改了文件它就会变。
    ///
    /// 引擎只在初始化时读一次热词（这是它自己的限制），所以「文件改了、但还没
    /// 重载」只能靠比这个戳发现 —— 不比的话界面会一直说「当前生效 N 个词」，
    /// 而实际生效的是上一份清单。
    /// </summary>
    public static long FileStamp()
    {
        try
        {
            var info = new FileInfo(UserFilePath);
            if (!info.Exists) return 0;
            return info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>用系统默认程序打开清单。文件不存在时先建一份空模板出来。</summary>
    public static bool OpenInEditor()
    {
        string path = UserFilePath;
        try
        {
            if (!File.Exists(path))
            {
                if (!SeedFromTemplate(path)) return false;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            AppLogger.Info($"已打开热词清单：{path}", "Hotwords");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"打不开热词清单：{ex.Message}", "Hotwords");
            return false;
        }
    }

    /// <summary>界面上一行说明：几个词、超没超上限。</summary>
    public static string DescribeCount(int count) => count switch
    {
        0 => "尚未添加",
        <= RecommendedLimit => $"已生效 {count} 个",
        _ => $"已生效 {count} 个，建议不超过 {RecommendedLimit} 个",
    };

    internal static IReadOnlyList<string> Parse(IEnumerable<string> lines) => lines
        .Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith('#'))
        .Distinct()
        .ToArray();

    private static bool SeedFromTemplate(string targetPath)
    {
        try
        {
            string template = TemplatePath;
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

            if (File.Exists(template))
            {
                File.Copy(template, targetPath, overwrite: false);
                AppLogger.Info($"已把热词模板复制到用户目录：{targetPath}", "Hotwords");
                return true;
            }

            // 模板都没了：给一份带说明的空清单，用户至少知道往哪儿写。
            File.WriteAllText(targetPath, EmptyTemplate(), new UTF8Encoding(false));
            AppLogger.Info($"已新建空热词清单：{targetPath}", "Hotwords");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"建热词清单失败：{ex.Message}", "Hotwords");
            return false;
        }
    }

    private static string EmptyTemplate() => string.Join(Environment.NewLine,
        "# 语音识别热词清单",
        "#",
        "# 每行一个词，用来提升这些词被识别对的概率。空行和 # 开头的行会被忽略。",
        $"# 建议控制在 {RecommendedLimit} 个以内 —— 引擎用自动机匹配，太多会互相干扰。",
        "# 改完回到程序里点「重新加载」，立刻生效，不用重启。",
        string.Empty,
        string.Empty);
}
