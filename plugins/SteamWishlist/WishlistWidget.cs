using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CapsulPlugins;

namespace SteamWishlistPlugin;

/// <summary>
/// Виджет «Список желаемого Steam»: сверху игры со скидкой (процент, цена, старая цена, до какого числа), ниже — остальные
/// в порядке списка. Клик по игре — её страница в магазине. Шестерёнка — профиль и регион, правая кнопка — карточки.
/// </summary>
internal sealed class WishlistWidget : StackPanel
{
    private const int MaxOthers = 8;
    private readonly SteamWishlistPlugin _plugin;
    private readonly StackPanel _body = new();
    private readonly TextBlock _status;
    private bool _showAll;

    public WishlistWidget(SteamWishlistPlugin plugin)
    {
        _plugin = plugin;
        Width = 320;
        Button gear = Ui.Glyph("", () => _plugin.OpenSettings(), "Профиль и регион");
        Button refresh = Ui.Glyph("", () => _ = _plugin.RefreshAsync(force: true), "Проверить цены");
        Children.Add(Ui.Header("Список желаемого Steam", out _status, refresh, gear));
        Children.Add(new ScrollViewer { Content = _body, MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var menu = new ContextMenu();
        var alerts = new MenuItem { Header = "Карточка, когда игра подешевела", IsCheckable = true };
        menu.Opened += (_, _) => alerts.IsChecked = _plugin.Settings.Alerts;
        alerts.Click += (_, _) => _plugin.SetAlerts(alerts.IsChecked);
        menu.Items.Add(alerts);
        ContextMenu = menu;

        Loaded += (_, _) =>
        {
            _plugin.Updated += OnUpdated;
            _ = _plugin.RefreshAsync();
        };
        Unloaded += (_, _) => _plugin.Updated -= OnUpdated;
        Render();
    }

    private void OnUpdated() => Dispatcher.BeginInvoke(new Action(Render));

    private void Render()
    {
        _body.Children.Clear();
        if (!_plugin.Settings.HasProfile)
        {
            _status.Text = "профиль не указан";
            _body.Children.Add(Link("Указать профиль Steam…", () => _plugin.OpenSettings()));
            return;
        }

        WishlistSnapshot snap = _plugin.Snapshot;
        List<GamePrice> games = snap.Games;
        _status.Text = _plugin.Busy ? "Проверяю цены…"
            : snap.At == default ? "ещё не проверял"
            : $"{snap.At.ToLocalTime():dd.MM HH:mm} · {games.Count} {Format.Plural(games.Count, "игра", "игры", "игр")} · {snap.Country}";
        if (_plugin.Error != null)
        {
            TextBlock e = Look.Wrap(_plugin.Error, 11.5);
            e.Foreground = Look.Bad;
            e.Margin = new Thickness(0, 0, 0, 4);
            _body.Children.Add(e);
        }
        if (games.Count == 0) return;

        var sales = games.Where(g => g.OnSale).OrderByDescending(g => g.DiscountPct).ToList();
        _body.Children.Add(Ui.Section(sales.Count > 0 ? $"Скидки: {sales.Count}" : "Скидок сейчас нет"));
        foreach (GamePrice g in sales) _body.Children.Add(Game(g));

        var others = games.Where(g => !g.OnSale).ToList();
        if (others.Count == 0) return;
        _body.Children.Add(Ui.Section("Без скидки"));
        foreach (GamePrice g in _showAll ? others : others.Take(MaxOthers)) _body.Children.Add(Game(g));
        if (others.Count > MaxOthers)
            _body.Children.Add(Link(_showAll ? "Свернуть" : $"Ещё {others.Count - MaxOthers}…", () =>
            {
                _showAll = !_showAll;
                Render();
            }));
    }

    private FrameworkElement Game(GamePrice g)
    {
        string value;
        string? note = null;
        Brush? brush = null;
        if (g.Unavailable)
        {
            value = "—";
            note = "не продаётся в этом регионе";
        }
        else if (g.Free) value = "бесплатно";
        else if (g.FinalCents == null)
        {
            value = "—";
            note = "нет цены";
        }
        else
        {
            value = g.Formatted;
            var parts = new List<string>();
            if (g.OnSale)
            {
                brush = Look.Good;
                parts.Add($"−{g.DiscountPct}%");
                if (g.FormattedOriginal.Length > 0) parts.Add("было " + g.FormattedOriginal);
                if (g.DiscountEnds != null) parts.Add(WishlistText.Until(g.DiscountEnds));
            }
            if (_plugin.Book.Games.TryGetValue(g.AppId, out PriceRecord? r) && r.LowestCents != null)
            {
                if (g.FinalCents <= r.LowestCents) { if (g.OnSale) parts.Add("минимум"); }
                else parts.Add("минимум " + r.LowestFormatted);
            }
            if (parts.Count > 0) note = string.Join(" · ", parts);
        }
        FrameworkElement line = Ui.Line(g.Name, value, note, brush);
        if (line is Panel panel) panel.Background = Brushes.Transparent; // клик по всей строке, а не только по тексту
        line.Cursor = Cursors.Hand;
        line.ToolTip = "Открыть в магазине Steam";
        line.MouseLeftButtonUp += (_, _) => Open($"https://store.steampowered.com/app/{g.AppId}");
        return line;
    }

    private static TextBlock Link(string text, Action click)
    {
        TextBlock t = Look.T(text, 11.5, sub: true);
        t.Margin = new Thickness(0, 6, 0, 0);
        t.Cursor = Cursors.Hand;
        t.TextDecorations = TextDecorations.Underline;
        t.MouseLeftButtonUp += (_, _) => click();
        return t;
    }

    private static void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // нет браузера — ничего
        }
    }
}

/// <summary>Профиль Steam, регион магазина и когда присылать карточки — с проверкой списка желаемого.</summary>
internal sealed class WishlistSettingsWindow : Window
{
    private static readonly (string code, string name)[] Countries =
    {
        ("RU", "Россия (рубли)"), ("KZ", "Казахстан (тенге)"), ("UA", "Украина"), ("BY", "Беларусь"),
        ("TR", "Турция"), ("AR", "Аргентина"), ("PL", "Польша (евро)"), ("DE", "Германия (евро)"), ("US", "США (доллары)"),
    };

    private static readonly (AlertMode mode, string name)[] Modes =
    {
        (AlertMode.Smart, "Новая скидка или новый минимум цены"),
        (AlertMode.AnyDrop, "Любое снижение цены"),
        (AlertMode.Threshold, "Только скидка от порога"),
    };

    public WishlistSettingsWindow(SteamWishlistPlugin plugin, string folder)
    {
        WishlistSettings s = plugin.Settings;
        Title = "Цены Steam — настройки";
        Width = 470;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x26));
        Foreground = Look.Text;
        FontFamily = Look.Font;

        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(Look.T("Профиль Steam: ссылка, имя профиля или SteamID64", 12.5));
        var profile = Box(s.Profile);
        p.Children.Add(profile);

        p.Children.Add(Look.T("Регион магазина (от него цены и валюта)", 12.5));
        var country = new ComboBox { Margin = new Thickness(0, 3, 0, 8), IsEditable = true };
        foreach ((string code, string name) in Countries) country.Items.Add($"{code} — {name}");
        int ci = Array.FindIndex(Countries, c => c.code == s.Country);
        if (ci >= 0) country.SelectedIndex = ci;
        else country.Text = s.Country;
        p.Children.Add(country);

        var alerts = new CheckBox { Content = "Карточка, когда игра подешевела", IsChecked = s.Alerts, Foreground = Look.Text, Margin = new Thickness(0, 2, 0, 4) };
        p.Children.Add(alerts);
        var mode = new ComboBox { Margin = new Thickness(0, 0, 0, 4) };
        foreach ((AlertMode _, string name) in Modes) mode.Items.Add(name);
        mode.SelectedIndex = Math.Max(0, Array.FindIndex(Modes, m => m.mode == s.Mode));
        p.Children.Add(mode);
        var thresholdRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 8) };
        thresholdRow.Children.Add(Look.T("Порог скидки, %: ", 12.5));
        var threshold = Box(s.MinDiscount.ToString());
        threshold.Width = 60;
        threshold.Margin = new Thickness(4, 0, 0, 0);
        thresholdRow.Children.Add(threshold);
        p.Children.Add(thresholdRow);
        void SyncThreshold() => thresholdRow.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        mode.SelectionChanged += (_, _) => SyncThreshold();
        SyncThreshold();

        TextBlock hint = Look.Wrap("Ключ API не нужен, но список желаемого должен быть открыт: Steam → профиль → Редактировать → " +
                                   "Приватность → «Сведения об играх»: Открытые. Плагин проверяет цены раз в " + s.EveryHours +
                                   " часа и помнит самую низкую цену, что видел у каждой игры.", 11.5);
        hint.Margin = new Thickness(0, 4, 0, 8);
        p.Children.Add(hint);
        TextBlock result = Look.Wrap("", 12, sub: false);
        p.Children.Add(result);

        string Country() => (country.SelectedIndex >= 0 ? Countries[country.SelectedIndex].code : country.Text.Trim()).ToUpperInvariant() is { Length: 2 } c ? c : "";

        var test = new Button { Content = "Проверить", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 10, 8, 0) };
        test.Click += async (_, _) =>
        {
            result.Foreground = Look.Sub;
            result.Text = "Спрашиваю Steam…";
            try
            {
                string id = await SteamClient.ResolveAsync(profile.Text);
                List<WishlistEntry> list = await SteamClient.WishlistAsync(id);
                result.Foreground = list.Count > 0 ? Look.Good : Look.Warn;
                result.Text = list.Count > 0
                    ? $"Работает: SteamID {id}, в списке желаемого {list.Count} {Format.Plural(list.Count, "игра", "игры", "игр")}."
                    : $"Профиль найден (SteamID {id}), но список желаемого пуст или закрыт настройками приватности.";
            }
            catch (Exception ex)
            {
                result.Foreground = Look.Bad;
                result.Text = ex is FormatException or SteamException ? ex.Message : "Steam не отвечает: " + ex.Message;
            }
        };
        var save = new Button { Content = "Сохранить", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 10, 0, 0), IsDefault = true };
        save.Click += async (_, _) =>
        {
            string c = Country();
            if (c.Length == 0)
            {
                result.Foreground = Look.Bad;
                result.Text = "Регион — двухбуквенный код страны: RU, KZ, US…";
                return;
            }
            try
            {
                bool changed = profile.Text.Trim() != s.Profile || s.SteamId.Length == 0;
                if (changed)
                {
                    result.Foreground = Look.Sub;
                    result.Text = "Ищу профиль…";
                    s.SteamId = profile.Text.Trim().Length == 0 ? "" : await SteamClient.ResolveAsync(profile.Text);
                    s.Profile = profile.Text.Trim();
                }
                s.Country = c;
                s.Alerts = alerts.IsChecked == true;
                s.Mode = Modes[Math.Max(0, mode.SelectedIndex)].mode;
                if (int.TryParse(threshold.Text.Trim().TrimEnd('%'), out int t)) s.MinDiscount = Math.Clamp(t, 1, 99);
                s.Save(folder);
                if (changed) plugin.ProfileChanged();
                DialogResult = true;
            }
            catch (Exception ex)
            {
                result.Foreground = Look.Bad;
                result.Text = ex is FormatException or SteamException ? ex.Message : "Не сохранилось: " + ex.Message;
            }
        };
        if (Application.Current?.TryFindResource("PillButton") is Style pill) test.Style = pill;
        if (Application.Current?.TryFindResource("AccentButton") is Style accent) save.Style = accent;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(test);
        buttons.Children.Add(save);
        p.Children.Add(buttons);
        Content = p;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
    }

    private static TextBox Box(string text) => new()
    {
        Text = text,
        Margin = new Thickness(0, 3, 0, 8),
        Padding = new Thickness(6, 4, 6, 4),
        Background = Look.Tile,
        Foreground = Look.Text,
        CaretBrush = Brushes.White,
        BorderBrush = Look.Sub,
    };
}
