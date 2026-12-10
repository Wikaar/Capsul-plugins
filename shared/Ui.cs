using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CapsulPlugins;

/// <summary>Цвета и шрифт — из темы Дока (если есть), иначе свои. Как в плагине Synology NAS.</summary>
internal static class Look
{
    public static Brush Text => Res("TextBrush", Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    public static Brush Sub => Res("SubTextBrush", Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));
    public static Brush Accent => Res("AccentBrush", Color.FromRgb(0x8B, 0x7C, 0xFF));
    public static Brush Tile => Res("TileBrush", Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    public static readonly Brush Good = Frozen(Color.FromRgb(0x5E, 0xD3, 0x8B));
    public static readonly Brush Bad = Frozen(Color.FromRgb(0xFF, 0x8A, 0x8A));
    public static readonly Brush Warn = Frozen(Color.FromRgb(0xFF, 0xC8, 0x57));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    public static FontFamily Font => Application.Current?.TryFindResource("UiFont") as FontFamily ?? new FontFamily("Segoe UI");

    public static TextBlock T(string text, double size, bool sub = false, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontFamily = Font,
        Foreground = sub ? Sub : Text,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    public static TextBlock Wrap(string text, double size, bool sub = true)
    {
        TextBlock t = T(text, size, sub);
        t.TextWrapping = TextWrapping.Wrap;
        t.TextTrimming = TextTrimming.None;
        return t;
    }
}

/// <summary>Кирпичики виджетов: заголовок с кнопками, полоска, строка «название — значение».</summary>
internal static class Ui
{
    /// <summary>Шапка: заголовок, строка статуса под ним и кнопки справа.</summary>
    public static DockPanel Header(string title, out TextBlock status, params Button[] buttons)
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        for (int i = buttons.Length - 1; i >= 0; i--)
        {
            DockPanel.SetDock(buttons[i], Dock.Right);
            head.Children.Add(buttons[i]);
        }
        var box = new StackPanel();
        box.Children.Add(Look.T(title, 15, bold: true));
        status = Look.T("", 11, sub: true);
        box.Children.Add(status);
        head.Children.Add(box);
        return head;
    }

    /// <summary>Подзаголовок раздела внутри виджета.</summary>
    public static TextBlock Section(string text)
    {
        TextBlock t = Look.T(text, 12.5, bold: true);
        t.Margin = new Thickness(0, 8, 0, 2);
        return t;
    }

    /// <summary>Название слева, значение справа и полоска заполнения под ними (жёлтая от 75%, красная от 90%).</summary>
    public static FrameworkElement Bar(string name, double percent, string value, string? note = null)
    {
        var box = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
        var row = new DockPanel();
        TextBlock v = Look.T(value, 12, sub: true);
        DockPanel.SetDock(v, Dock.Right);
        row.Children.Add(v);
        row.Children.Add(Look.T(name, 12.5));
        box.Children.Add(row);
        var track = new Grid { Height = 5, Margin = new Thickness(0, 3, 0, 0) };
        track.Children.Add(new Border { Background = Look.Tile, CornerRadius = new CornerRadius(2.5) });
        double p = Math.Clamp(percent / 100, 0, 1);
        var fill = new Border
        {
            Background = p >= 0.9 ? Look.Bad : p >= 0.75 ? Look.Warn : Look.Accent,
            CornerRadius = new CornerRadius(2.5),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        track.SizeChanged += (_, e) => fill.Width = e.NewSize.Width * p;
        track.Children.Add(fill);
        box.Children.Add(track);
        if (!string.IsNullOrEmpty(note))
        {
            TextBlock n = Look.T(note, 11, sub: true);
            n.Margin = new Thickness(0, 2, 0, 0);
            box.Children.Add(n);
        }
        return box;
    }

    /// <summary>Строка: название слева, значение справа, мелкая подпись под ними.</summary>
    public static FrameworkElement Line(string name, string value, string? note = null, Brush? valueBrush = null)
    {
        var box = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
        var row = new DockPanel();
        TextBlock v = Look.T(value, 13, bold: true);
        if (valueBrush != null) v.Foreground = valueBrush;
        DockPanel.SetDock(v, Dock.Right);
        row.Children.Add(v);
        row.Children.Add(Look.T(name, 12.5));
        box.Children.Add(row);
        if (!string.IsNullOrEmpty(note))
        {
            TextBlock n = Look.T(note, 11, sub: true);
            n.Margin = new Thickness(0, 1, 0, 0);
            box.Children.Add(n);
        }
        return box;
    }

    /// <summary>Круглая кнопка со значком Segoe MDL2 (стиль RoundButton из темы Дока).</summary>
    public static Button Glyph(string glyph, Action click, string tip)
    {
        var b = new Button
        {
            Content = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Width = 28,
            Height = 28,
            ToolTip = tip,
            Margin = new Thickness(4, 0, 0, 0),
        };
        if (Application.Current?.TryFindResource("RoundButton") is Style st) b.Style = st;
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Кнопка-«пилюля» (стиль PillButton из темы Дока).</summary>
    public static Button Pill(string text, Action click, bool active = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 2, 10, 3), Margin = new Thickness(0, 0, 6, 0), FontFamily = Look.Font };
        string key = active ? "AccentButton" : "PillButton";
        if (Application.Current?.TryFindResource(key) is Style st) b.Style = st;
        else if (active) b.FontWeight = FontWeights.SemiBold;
        b.Click += (_, _) => click();
        return b;
    }
}
