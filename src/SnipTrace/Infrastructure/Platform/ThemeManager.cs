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

        // 必须「替换」而不是「追加」：MergedDictionaries 的查找是**逆序**的（后加入的优先），
        // 只要旧画刷字典还留在列表里，新主题就会被旧主题盖掉（表现为选了浅色仍是深色）。
        // 因此按文件名定位现有的 Brushes.*.xaml，就地把内容换掉；找不到才插到最前面。
        for (int i = 0; i < dictionaries.Count; i++)
        {
            string source = dictionaries[i].Source?.OriginalString ?? string.Empty;
            if (source.EndsWith("Brushes.Dark.xaml", StringComparison.OrdinalIgnoreCase)
                || source.EndsWith("Brushes.Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries[i] = brushes;
                return;
            }
        }

        dictionaries.Insert(0, brushes);
    }
}
