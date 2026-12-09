using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using SnipTrace.Domain;

namespace SnipTrace.App.Infrastructure.Platform;

/// <summary>界面语言：替换应用级字符串字典，XAML 通过 DynamicResource 实时刷新。</summary>
public sealed record LanguageOption(string Code, string DisplayName);

public static class LanguageManager
{
    public static IReadOnlyList<LanguageOption> Supported { get; } = new[]
    {
        new LanguageOption(LanguageModes.English, "English"),
        new LanguageOption(LanguageModes.SimplifiedChinese, "简体中文"),
        new LanguageOption(LanguageModes.TraditionalChinese, "繁體中文"),
        new LanguageOption(LanguageModes.Japanese, "日本語"),
        new LanguageOption(LanguageModes.Korean, "한국어"),
        new LanguageOption(LanguageModes.French, "Français"),
        new LanguageOption(LanguageModes.Spanish, "Español"),
        new LanguageOption(LanguageModes.Italian, "Italiano")
    };

    public static string Current { get; private set; } = LanguageModes.English;

    public static event Action? Changed;

    /// <summary>英文回退字典：缺失译文时不再回落到中文键名。</summary>
    private static ResourceDictionary? _fallback;

    public static void Apply(string language)
    {
        string code = LanguageModes.Normalize(language);
        Current = code;

        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (CultureNotFoundException)
        {
            // 语言包缺失时保留系统区域设置，字符串字典仍能工作。
        }

        var dictionaries = Application.Current?.Resources.MergedDictionaries;
        if (dictionaries is null) return;

        var strings = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/Localization/Lang.{code}.xaml")
        };

        // 回退字典只建一次：语言切换后仍可用它补齐缺失译文。
        _fallback ??= new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Localization/Lang.en-US.xaml")
        };

        int index = -1;
        for (int i = 0; i < dictionaries.Count; i++)
        {
            string source = dictionaries[i].Source?.OriginalString ?? string.Empty;
            if (source.Contains("/Localization/Lang.", StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        if (index >= 0) dictionaries[index] = strings;
        else dictionaries.Add(strings);

        Changed?.Invoke();
    }

    /// <summary>取当前语言的文案；缺项依次回退到英文、再回退到键名本身。</summary>
    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return key;
        if (Application.Current?.TryFindResource(key) is string value && value.Length > 0) return value;
        if (_fallback is not null && _fallback[key] is string english && english.Length > 0) return english;
        return key;
    }
}
