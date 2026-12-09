using System;
using System.Windows;
using SnipTrace.Domain;

namespace SnipTrace.App.Infrastructure.Platform;

/// <summary>深浅色主题切换：替换应用级画刷字典，样式通过 DynamicResource 实时刷新。</summary>
public static class ThemeManager
{
    public static void Apply(string theme)
    {
        string normalized = ThemeModes.Normalize(theme);
        var dictionaries = Application.Current.Resources.MergedDictionaries;

        var brushes = new ResourceDictionary
        {
            Source = new Uri(
                normalized == ThemeModes.Light
                    ? "pack://application:,,,/Themes/Brushes.Light.xaml"
                    : "pack://application:,,,/Themes/Brushes.Dark.xaml")
        };

        // 按来源定位画刷字典：Themes/Tokens.xaml 也必须保留在合并列表里，
        // 不能再假设画刷固定是第 0 个（改为按 URI 匹配，找不到再插到最前）。
        for (int i = 0; i < dictionaries.Count; i++)
        {
            string source = dictionaries[i].Source?.OriginalString ?? string.Empty;
            if (source.Contains("/Themes/Brushes.", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries[i] = brushes;
                return;
            }
        }

        dictionaries.Insert(0, brushes);
    }
}
