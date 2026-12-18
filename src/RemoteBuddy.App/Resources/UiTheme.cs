// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Runtime.CompilerServices;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace RemoteBuddy.App.Resources;

internal static class UiTheme
{
    private static readonly Dictionary<string, string> LightColors = new(StringComparer.OrdinalIgnoreCase)
    {
        // 旧页面以深色值索引的调色板。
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

    private static readonly Dictionary<string, (string Light, string Dark)> Colors = new()
    {
        ["PrimaryBackgroundBrush"] = ("#F4F7FB", "#14191F"),
        ["SidebarBackgroundBrush"] = ("#EDF2F8", "#181E26"),
        ["CardBackgroundBrush"] = ("#FFFFFF", "#1E2630"),
        ["AccentColorBrush"] = ("#2264D7", "#3578E8"),
        ["PrimaryTextBrush"] = ("#172742", "#EDF3FB"),
        ["SecondaryTextBrush"] = ("#566982", "#A7B7CB"),
        ["BorderColorBrush"] = ("#DFE6F0", "#303B49"),
        ["ButtonHoverBrush"] = ("#E6EDF7", "#303D4F"),
        ["ControlBackgroundBrush"] = ("#EFF3F9", "#263343"),
        ["InputBackgroundBrush"] = ("#FFFFFF", "#18212B"),
        ["AccentHoverBrush"] = ("#1655B6", "#4586EC"),
        ["ControlBorderBrush"] = ("#CAD5E2", "#48586D"),
        ["NavActiveBackgroundBrush"] = ("#FFFFFF", "#2A384C"),
        ["NavActiveTextBrush"] = ("#FFFFFF", "#FFFFFF"),
        ["NavTransparentBrush"] = ("#00FFFFFF", "#00FFFFFF"),
        ["SelectionTintBrush"] = ("#DBEBFF", "#273F61"),
        ["SelectionTintBorderBrush"] = ("#96BBED", "#4567A4"),
        ["SuccessTextBrush"] = ("#097457", "#56DBB1"),
        ["WarningTextBrush"] = ("#94500B", "#FFBC6D"),
        ["DangerTextBrush"] = ("#BF3049", "#FF8494"),
        ["HudBackgroundBrush"] = ("#E9E9EC", "#35353A"),
        ["HudBorderBrush"] = ("#CBCBD1", "#56565C"),
        ["AudioWaveBrush"] = ("#0D9883", "#54E8BD"),
        ["LinkBrush"] = ("#185DC8", "#88BCFF"),
        ["BluePanelBrush"] = ("#E2EEFF", "#1C304C"),
        ["TealPanelBrush"] = ("#DAF4F1", "#153835"),
        ["TealBrush"] = ("#087A73", "#5DDFCB"),
        ["RingBrush"] = ("#84B4FA", "#4E8FDD"),
        ["QuietBrush"] = ("#697E99", "#92A7BF"),
        ["WaveTintBrush"] = ("#24B6A7", "#39DDC7"),
        ["SoftBlueBrush"] = ("#DCE9FC", "#233B59"),
        ["BannerBrush"] = ("#FFF1DC", "#392E24"),
        ["BannerEdgeBrush"] = ("#F4DAAE", "#634C37"),
        ["SwitchOffBrush"] = ("#B9C6D6", "#526278"),
        ["GlassWhiteBrush"] = ("#B0FFFFFF", "#1CFFFFFF"),
    };

    // Keep each dictionary independent. A preview or test may use a separate dispatcher.
    private static readonly ConditionalWeakTable<ResourceDictionary, Dictionary<string, ThemeColor>> Sources = new();

    internal static IEnumerable<string> AllResourceKeys =>
        LightColors.Keys.Select(ResourceKey).Concat(Colors.Keys);

    internal static void Apply(Application application, bool dark = false)
    {
#pragma warning disable WPF0001
        application.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
        FillResources(application.Resources, dark);
    }

    internal static void FillResources(ResourceDictionary resources, bool useDark = false)
    {
        foreach (var (dark, light) in LightColors)
            UpdateBrush(resources, ResourceKey(dark), useDark ? dark : light);
        foreach (var (key, pair) in Colors)
            UpdateBrush(resources, key, useDark ? pair.Dark : pair.Light);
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

    private static void UpdateBrush(ResourceDictionary resources, string key, string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        var sources = Sources.GetOrCreateValue(resources);
        if (sources.TryGetValue(key, out var source))
        {
            source.Color = color;
            return;
        }

        source = new ThemeColor { Color = color };
        sources.Add(key, source);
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
