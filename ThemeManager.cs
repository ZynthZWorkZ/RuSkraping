using System;
using System.Windows;

namespace RuSkraping;

public enum AppTheme
{
    Dark,
    Light
}

/// <summary>
/// Swaps the active color ResourceDictionary at runtime so all open windows
/// using DynamicResource brushes update immediately, and persists the choice.
/// </summary>
public static class ThemeManager
{
    public static AppTheme Current { get; private set; } = AppTheme.Dark;

    public static event Action<AppTheme>? ThemeChanged;

    /// <summary>
    /// Loads the saved theme preference and applies it. Call once at startup.
    /// </summary>
    public static void Initialize()
    {
        var saved = SettingsStorage.LoadTheme();
        var theme = saved.Equals("Light", StringComparison.OrdinalIgnoreCase) ? AppTheme.Light : AppTheme.Dark;
        Apply(theme, persist: false);
    }

    public static void Apply(AppTheme theme, bool persist = true)
    {
        var app = Application.Current;
        if (app == null)
            return;

        var uri = theme == AppTheme.Dark
            ? new Uri("Themes/DarkColors.xaml", UriKind.Relative)
            : new Uri("Themes/LightColors.xaml", UriKind.Relative);

        var newDictionary = new ResourceDictionary { Source = uri };
        var merged = app.Resources.MergedDictionaries;

        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (merged[i].Contains("ThemeName"))
                merged.RemoveAt(i);
        }

        merged.Add(newDictionary);

        Current = theme;

        if (persist)
            SettingsStorage.SaveTheme(theme.ToString());

        ThemeChanged?.Invoke(theme);
    }

    public static void Toggle() => Apply(Current == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);
}
