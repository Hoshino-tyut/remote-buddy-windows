// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace RemoteBuddy.App.Resources;

internal static class UiTheme
{
    private static readonly Dictionary<string, string> LightColors = new(StringComparer.OrdinalIgnoreCase)
    {
        // ── macOS 浅色外观的系统色 ──
        // 窗口底色 #F5F5F7  侧栏 #ECECEC  卡片 #FFFFFF
        // 文字主色 #1D1D1F  次要 #6E6E73  分割线 #D1D1D6
        // 强调蓝 #007AFF（macOS 浅色系统蓝）  悬停 #E5E5EA
        ["#1E1C1E"] = "#F5F5F7", ["#2A282A"] = "#ECECEC", ["#323034"] = "#FFFFFF",
        ["#0A84FF"] = "#007AFF", ["#F5F5F7"] = "#1D1D1F", ["#98989D"] = "#6E6E73",
        ["#3A383C"] = "#D1D1D6", ["#3A3A3C"] = "#E5E5EA",

        // 语义色：纯正的苹果绿/橙/红在白底上对比度太低，浅色下要压深一档。
        ["#30D158"] = "#248A3D", ["#FF9F0A"] = "#B25000", ["#FF453A"] = "#C4271E",

        // 列表选中行的淡色底：深色那套是亮蓝的 18% 透明，浅色下换成深一档的
        // 系统蓝 18%，两种外观下的观感一致。
        ["#2E0A84FF"] = "#24007AFF", ["#660A84FF"] = "#5C007AFF",

        // 语音提示浮层：银灰在浅色下是浅银，深色下是深银灰。
        // 电子绿同理 —— 荧光绿直接铺在浅银上等于看不见，得换成可读的深绿。
        ["#35353A"] = "#E9E9EC", ["#56565C"] = "#CBCBD1", ["#00FF41"] = "#00A63A",

        // 控件语义色的浅色对应
        ["#262427"] = "#FFFFFF", ["#409CFF"] = "#0051D5", ["#48484A"] = "#D1D1D6",

        ["#1E1E1E"] = "#F4F6F9", ["#252526"] = "#E9EDF2", ["#2D2D30"] = "#FFFFFF",
        ["#111"] = "#EDF1F5", ["#222"] = "#E0E6ED", ["#17191D"] = "#F2F5F8",
        ["#1A1D20"] = "#F0F3F7", ["#1B1D22"] = "#F1F4F8", ["#1D1F23"] = "#E7ECF2",
        ["#1F2328"] = "#EDF3FA", ["#202226"] = "#E8EDF3", ["#22252A"] = "#F0F3F7",
        ["#23252A"] = "#F2F5F8", ["#24262B"] = "#EEF2F6", ["#24272D"] = "#E8EDF3",
        ["#25272B"] = "#F1F4F8", ["#25272C"] = "#EDF1F5", ["#252A30"] = "#EEF2F6",
        ["#27292E"] = "#FFFFFF", ["#282B32"] = "#F2F5F8", ["#2A2D33"] = "#EBEFF4",
        ["#2D3036"] = "#E9EEF4", ["#1D1F24"] = "#E9EEF4", ["#333842"] = "#E8EDF4",
        ["#34373D"] = "#DFE5EE", ["#383B42"] = "#DFE5EE", ["#3B3F47"] = "#D5DDE7",
        ["#3C4048"] = "#CDD6E2", ["#3D4149"] = "#CDD6E2", ["#3E3E42"] = "#CED6E0",
        ["#3E4249"] = "#CED6E0", ["#333740"] = "#CED6E0", ["#454A54"] = "#BDC8D6",
        ["#494E59"] = "#B8C3D0", ["#4A5260"] = "#B8C3D0", ["#555555"] = "#ABB8C7",
        ["#FFF"] = "#172432", ["#FFFFFF"] = "#172432", ["#AAAAAA"] = "#526174",
        ["#A6ADB9"] = "#4E5E72", ["#AAB1BE"] = "#4E5E72", ["#BBBBBB"] = "#4E5E72",
        ["#CCC"] = "#405166", ["#888888"] = "#546478", ["#7A818D"] = "#546478",
        ["#D0D5DF"] = "#41546A", ["#D9FFFFFF"] = "#DA24364D", ["#E6FFFFFF"] = "#E623344A",
        ["#B3FFFFFF"] = "#B323344A", ["#38FFFFFF"] = "#4D657E9A",
        ["#EE1B1D22"] = "#F7FAFCFF", ["#FF24272D"] = "#FFF2F5F8", ["#FF2E323B"] = "#FFCDD7E4",
        ["#1B2B3F"] = "#E8F1FC", ["#1B3C5E"] = "#D9EAFF", ["#1D3E5E"] = "#DFEDFC",
        ["#1E2836"] = "#E7EFF9", ["#2F5987"] = "#81A8D3", ["#385373"] = "#7A9FCB",
        ["#4DA6FF"] = "#005B9B", ["#7BC3FF"] = "#075D99", ["#82C4FF"] = "#004B84",
        ["#88CCFF"] = "#075D99", ["#A9D7FF"] = "#005B9B", ["#83D8C4"] = "#09684F",
        ["#15281C"] = "#F0FAF4", ["#1C3827"] = "#E3F6E9", ["#2D6A42"] = "#5C9D73",
        ["#00CC66"] = "#087640", ["#00E676"] = "#087640", ["#44FF88"] = "#087640",
        ["#332200"] = "#FFF2D7", ["#2B1D00"] = "#FFF2D7", ["#3D2E18"] = "#FFF1D9",
        ["#664400"] = "#B9812D", ["#8A5A1A"] = "#AB7426", ["#B87A28"] = "#986620",
        ["#E67E22"] = "#995209", ["#FF9900"] = "#965708", ["#FFAA33"] = "#85520A",
        ["#FFB347"] = "#85520A", ["#FFCC66"] = "#85520A", ["#FFD480"] = "#724607",
        ["#382326"] = "#FCECEE", ["#3D1818"] = "#FCE6E6", ["#663333"] = "#B66E72",
        ["#8A2D2D"] = "#B36267", ["#D07578"] = "#BC6F73", ["#FF4444"] = "#A3212A",
        ["#FF6666"] = "#A3212A", ["#FFD0D0"] = "#942530",
        ["#888A92A0"] = "#AA60758D", ["#FF9F43"] = "#995209",
        ["#3399FF"] = "#1A67AE", ["#CCFFFFFF"] = "#CC253346",
        ["#4682B4"] = "#406488", ["#CD853F"] = "#966125",
        ["#007ACC"] = "#005FA3", ["#337AB7"] = "#235F90",
        ["#666666"] = "#586677", ["#28007ACC"] = "#18005FA3",
        ["#38007ACC"] = "#28005FA3", ["#30FF9F43"] = "#22C06B12",
        ["#2A8A92A0"] = "#2260758D", ["#35FF9F43"] = "#28C06B12",
        ["#AB94FF"] = "#653DAA", ["#372951"] = "#F0E8FF"
    };

    private static readonly Dictionary<string, string> SharedColors = new()
    {
        // ── macOS 风格配色 ──
        // 深色模式：中性灰黑底（带轻微蓝调，比纯灰更耐看）+ 蓝色强调色。
        // 这套取值参照 macOS 深色外观的系统色：
        //   窗口底色    #1E1C1E  侧栏 #2A282A  卡片 #323034
        //   文字主色    #F5F5F7  次要 #98989D  分割线 #3A383C
        //   强调蓝      #0A84FF（macOS 系统蓝）
        //   悬停        #3A3A3C（macOS 控件悬停灰）
        ["PrimaryBackgroundBrush"] = "#1E1C1E",
        ["SidebarBackgroundBrush"] = "#2A282A",
        ["CardBackgroundBrush"] = "#323034",
        ["AccentColorBrush"] = "#0A84FF",
        ["PrimaryTextBrush"] = "#F5F5F7",
        ["SecondaryTextBrush"] = "#98989D",
        ["BorderColorBrush"] = "#3A383C",
        ["ButtonHoverBrush"] = "#3A3A3C",

        // 控件语义色：按钮、输入框、链接悬停。
        // 单独定义而不是复用卡片色 —— 控件需要比卡片略亮一档才有层次。
        ["ControlBackgroundBrush"] = "#3A3A3C",
        ["InputBackgroundBrush"] = "#262427",
        ["AccentHoverBrush"] = "#409CFF",

        // 控件描边：macOS 的输入框、下拉框、按钮都靠这一条细边勾轮廓，
        // 比卡片分割线略亮一档，浅色下是中性浅灰。
        ["ControlBorderBrush"] = "#48484A",

        // 侧栏选中项：macOS 是整行铺系统蓝（浅色 #007AFF / 深色 #0A84FF），
        // 这里的深色值会被浅色映射自动换成 #007AFF。
        ["NavActiveBackgroundBrush"] = "#0A84FF",

        // 列表选中行的底色：**淡色**，不是整块实心强调蓝。
        // 实心蓝会跟列表项模板里的文字颜色打架 —— 模板里普遍给标题写了
        // PrimaryTextBrush、给副标题写了 SecondaryTextBrush，用户一选中，
        // 蓝底上就是黑字/灰字，直接看不清。淡色底不需要改任何模板，
        // 文字色保持不变也始终有对比度。
        ["SelectionTintBrush"] = "#2E0A84FF",
        ["SelectionTintBorderBrush"] = "#660A84FF",

        // 语义色：成功 / 警告 / 错误。文字用它，浅色模式下要压深才在白底上看得清，
        // 具体对应值写在下面 LightColors 里。
        ["SuccessTextBrush"] = "#30D158",
        ["WarningTextBrush"] = "#FF9F0A",
        ["DangerTextBrush"] = "#FF453A",

        // 语音提示浮层的银灰材质。
        // 它悬在任意桌面内容之上，所以自己带一套中性银灰 —— 不透明的银灰比半透明
        // 更稳：透明窗口里再叠半透明，投影边缘容易露出一圈方形底。
        ["HudBackgroundBrush"] = "#35353A",
        ["HudBorderBrush"] = "#56565C",

        // 音频波形柱：电子绿。深色下用纯亮绿，浅色下压深一档，
        // 否则荧光绿压在浅银灰上几乎看不见。
        ["AudioWaveBrush"] = "#00FF41"
    };

    /// <summary>
    /// 少数语义色在浅色和深色里取同一个值，不能参与明暗映射。
    /// 目前只有一样：侧栏选中项的文字——它永远是白字压在系统蓝上。
    /// 如果丢进上面那两张表，浅色模式下会被映射成深色字，蓝底深字就看不清了。
    /// </summary>
    private static readonly Dictionary<string, string> FixedColors = new()
    {
        ["NavActiveTextBrush"] = "#FFFFFF",
        // 未选中项没有底色，用全透明（自带无限透明黑，不影响点击）
        ["NavTransparentBrush"] = "#00000000"
    };

    private static readonly Dictionary<string, ThemeColor> ColorSources = new();

    /// <summary>
    /// 主题色定义的全部资源键。
    /// 给「资源键对账」测试用：XAML 里 {DynamicResource 某个键} 写错名字时，
    /// 编译期不报错、运行到那个控件才静默失效（不是崩，是颜色/样式莫名不出），
    /// 所以需要一个清单兜住拼写。
    /// </summary>
    internal static IEnumerable<string> AllResourceKeys =>
        LightColors.Keys.Select(ResourceKey)
            .Concat(SharedColors.Keys)
            .Concat(FixedColors.Keys);

    /// <summary>
    /// 界面固定浅色外观：启动时把浅色这一套写进应用资源，之后不再跟随系统，也不提供切换。
    /// </summary>
    internal static void Apply(Application application)
    {
#pragma warning disable WPF0001 // Use the WPF Fluent light palette for native controls and window chrome.
        application.ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001

        FillResources(application.Resources);
    }

    /// <summary>
    /// 把固定浅色主题的全部主题色写进任意资源字典。
    ///
    /// 和 <see cref="Apply"/> 分开的原因：界面测试不能创建 Application 实例，
    /// 否则 Application.Current 会被绑到某条测试线程上，之后别的测试在另一条
    /// 线程里解析 DynamicResource 就会撞线程亲和校验。测试改用这条入口，
    /// 往自己的字典里灌颜色，全程不碰进程级全局状态。
    /// </summary>
    internal static void FillResources(ResourceDictionary resources)
    {
        foreach (var (dark, light) in LightColors)
            UpdateBrush(resources, ResourceKey(dark), light);
        foreach (var (key, dark) in SharedColors)
            UpdateBrush(resources, key, ResolveColor(dark));
        foreach (var (key, value) in FixedColors)
            UpdateBrush(resources, key, value);
    }

    internal static Brush Brush(string dark)
    {
        if (Application.Current is { } app && app.Dispatcher.CheckAccess() &&
            app.Resources[ResourceKey(dark)] is Brush brush)
            return brush;
        var fallback = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark));
        fallback.Freeze();
        return fallback;
    }

    private static string ResourceKey(string color) => $"Palette_{color[1..].ToUpperInvariant()}";

    // 界面恒为浅色：共用色里的深色基准值一律换成浅色表里的对应值。
    private static string ResolveColor(string dark) =>
        LightColors.TryGetValue(dark, out string? light) ? light : dark;

    private static void UpdateBrush(ResourceDictionary resources, string key, string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        if (ColorSources.TryGetValue(key, out var source))
        {
            source.Color = color;
            return;
        }

        source = new ThemeColor { Color = color };
        ColorSources.Add(key, source);
        var brush = new SolidColorBrush();
        // An expression keeps brushes live even when WPF shares them in templates and bindings.
        BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
            new Binding(nameof(ThemeColor.Color)) { Source = source, Mode = BindingMode.OneWay });
        resources[key] = brush;
    }

    private sealed class ThemeColor : DependencyObject
    {
        public static readonly DependencyProperty ColorProperty =
            DependencyProperty.Register(nameof(Color), typeof(Color), typeof(ThemeColor));

        public Color Color
        {
            get => (Color)GetValue(ColorProperty);
            set => SetValue(ColorProperty, value);
        }
    }

}

public sealed class ThemeBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string color && color.StartsWith('#') ? UiTheme.Brush(color) : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
