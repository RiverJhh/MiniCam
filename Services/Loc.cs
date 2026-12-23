using System.Globalization;
using MiniCam.Models;

namespace MiniCam.Services;

/// <summary>
/// Zero-bloat bilingual (Simplified Chinese / English) localization helper with OS auto-detection
/// and instant live UI switching without restarting.
/// </summary>
public static class Loc
{
    public static AppLanguage CurrentSetting { get; private set; } = AppLanguage.Auto;
    public static bool IsEnglish { get; private set; }

    public static event Action? LanguageChanged;

    public static void Apply(AppLanguage language)
    {
        CurrentSetting = language;
        bool useEnglish = language switch
        {
            AppLanguage.ZhCn => false,
            AppLanguage.EnUs => true,
            _ => !CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
        };

        bool changed = IsEnglish != useEnglish;
        IsEnglish = useEnglish;
        if (changed)
        {
            LanguageChanged?.Invoke();
        }
    }

    public static string T(string zh, string en) => IsEnglish ? en : zh;
}
