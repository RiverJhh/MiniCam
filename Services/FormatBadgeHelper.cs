using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using MiniCam.Models;
using MediaColor = System.Windows.Media.Color;

namespace MiniCam.Services;

/// <summary>
/// Centralized color-coded format badge styling (MP4 = Sky Blue, MKV = Violet, GIF = Amber)
/// shared across Toolbar, PeekTab, ToastBanner, and Region Overlay headers.
/// </summary>
public static class FormatBadgeHelper
{
    private static readonly SolidColorBrush Mp4Bg = Freeze(MediaColor.FromArgb(0x2E, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush Mp4Border = Freeze(MediaColor.FromArgb(0x88, 0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush Mp4Fg = Freeze(MediaColor.FromRgb(0x38, 0xBD, 0xF8));

    private static readonly SolidColorBrush MkvBg = Freeze(MediaColor.FromArgb(0x2E, 0xA8, 0x55, 0xF7));
    private static readonly SolidColorBrush MkvBorder = Freeze(MediaColor.FromArgb(0x88, 0xA8, 0x55, 0xF7));
    private static readonly SolidColorBrush MkvFg = Freeze(MediaColor.FromRgb(0xC0, 0x84, 0xFC));

    private static readonly SolidColorBrush GifBg = Freeze(MediaColor.FromArgb(0x2E, 0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush GifBorder = Freeze(MediaColor.FromArgb(0x88, 0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush GifFg = Freeze(MediaColor.FromRgb(0xFB, 0xBF, 0x24));

    private static SolidColorBrush Freeze(MediaColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static void Apply(Border badgeBorder, TextBlock badgeText, OutputFormat format)
    {
        switch (format)
        {
            case OutputFormat.Mkv:
                badgeBorder.Background = MkvBg;
                badgeBorder.BorderBrush = MkvBorder;
                badgeText.Foreground = MkvFg;
                badgeText.Text = "MKV";
                break;
            case OutputFormat.Gif:
                badgeBorder.Background = GifBg;
                badgeBorder.BorderBrush = GifBorder;
                badgeText.Foreground = GifFg;
                badgeText.Text = "GIF";
                break;
            default:
                badgeBorder.Background = Mp4Bg;
                badgeBorder.BorderBrush = Mp4Border;
                badgeText.Foreground = Mp4Fg;
                badgeText.Text = "MP4";
                break;
        }
    }

    public static bool TryApplyFromFilePath(Border badgeBorder, TextBlock badgeText, string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        switch (ext)
        {
            case ".mp4":
                Apply(badgeBorder, badgeText, OutputFormat.Mp4);
                return true;
            case ".mkv":
                Apply(badgeBorder, badgeText, OutputFormat.Mkv);
                return true;
            case ".gif":
                Apply(badgeBorder, badgeText, OutputFormat.Gif);
                return true;
            default:
                return false;
        }
    }

    public static (string Text, SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Foreground) GetStyleForFilePath(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".mkv" => ("MKV", MkvBg, MkvBorder, MkvFg),
            ".gif" => ("GIF", GifBg, GifBorder, GifFg),
            ".mp4" => ("MP4", Mp4Bg, Mp4Border, Mp4Fg),
            _ => (ext.TrimStart('.').ToUpperInvariant() is { Length: > 0 } label ? label : "VID", Mp4Bg, Mp4Border, Mp4Fg)
        };
    }

    public static string GetFormatDisplayName(OutputFormat format) => format switch
    {
        OutputFormat.Mkv => "MKV",
        OutputFormat.Gif => "GIF",
        _ => "MP4"
    };
}
