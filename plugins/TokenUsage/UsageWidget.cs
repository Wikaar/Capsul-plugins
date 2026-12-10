using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CapsulPlugins;

namespace TokenUsagePlugin;

/// <summary>
/// Виджет «Расход токенов»: Сегодня / 7 дней / Месяц; по каждому источнику — всего токенов, вход · выход · кэш,
/// главная модель и маленький график за 14 дней; DeepSeek — потрачено и баланс. Шестерёнка — ключ DeepSeek.
/// </summary>
internal sealed class UsageWidget : StackPanel
{
    private readonly TokenUsagePlugin _plugin;
    private readonly StackPanel _body = new();
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
    private readonly TextBlock _status;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private Period _period = Period.Today;

    public UsageWidget(TokenUsagePlugin plugin)
    {
        _plugin = plugin;
        Width = 310;
        Button gear = Ui.Glyph("", () => _plugin.OpenSettings(), "Ключ DeepSeek");
        Button refresh = Ui.Glyph("", () => _ = _plugin.RefreshAsync(force: true), "Обновить");
        Children.Add(Ui.Header("Расход токенов", out _status, refresh, gear));
        Children.Add(_tabs);
        Children.Add(_body);

        _timer.Tick += (_, _) => _ = _plugin.RefreshAsync();
        Loaded += (_, _) =>
        {
            _plugin.Updated += OnUpdated;
            _timer.Start();
            _ = _plugin.RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _plugin.Updated -= OnUpdated;
            _timer.Stop();
        };
        Render();
    }

    private void OnUpdated() => Dispatcher.BeginInvoke(new Action(Render));

    private void Render()
    {
        _tabs.Children.Clear();
        foreach ((Period p, string text) in new[] { (Period.Today, "Сегодня"), (Period.Week, "7 дней"), (Period.Month, "Месяц") })
            _tabs.Children.Add(Ui.Pill(text, () =>
            {
                _period = p;
                Render();
            }, p == _period));

        _body.Children.Clear();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        LogScanner scanner = _plugin.Scanner;
        _status.Text = scanner.LastScan == default ? "Читаю журналы…" : "обновлено в " + scanner.LastScan.ToString("HH:mm");

        bool any = false;
        foreach ((string source, string name) in TokenUsagePlugin.Sources)
        {
            if (!scanner.Has(source)) continue; // программы нет на этом компьютере — строку не показываем
            any = true;
            (TokenCounts t, List<(string model, TokenCounts tokens)> models, long[] daily) =
                scanner.Read(l => (l.Sum(source, _period, today), l.Models(source, _period, today), l.Daily(source, 14, today)));
            string note = t.IsEmpty ? "не тратились"
                : $"вход {Format.Tokens(t.Input)} · выход {Format.Tokens(t.Output)} · кэш {Format.Tokens(t.Cache)}" +
                  (models.Count > 0 && models[0].model.Length > 0 ? "\n" + Model(models[0].model) + (models.Count > 1 ? $" и ещё {models.Count - 1}" : "") : "");
            FrameworkElement line = Ui.Line(name, t.IsEmpty ? "—" : Format.Tokens(t.Total), note);
            if (models.Count > 1)
                line.ToolTip = string.Join("\n", models.Take(8).Select(m => $"{Model(m.model)}: {Format.Tokens(m.tokens.Total)}"));
            _body.Children.Add(line);
            if (daily.Any(d => d > 0)) _body.Children.Add(Spark(daily));
        }
        if (!any && scanner.LastScan != default)
            _body.Children.Add(Look.Wrap("Журналов Claude Code и Codex на этом компьютере нет.", 11.5));

        RenderDeepSeek();
    }

    private void RenderDeepSeek()
    {
        if (!_plugin.Settings.HasDeepSeek)
        {
            var link = Look.T("DeepSeek: подключить ключ API…", 11.5, sub: true);
            link.Margin = new Thickness(0, 8, 0, 0);
            link.Cursor = Cursors.Hand;
            link.TextDecorations = TextDecorations.Underline;
            link.MouseLeftButtonUp += (_, _) => _plugin.OpenSettings();
            _body.Children.Add(link);
            return;
        }
        BalanceSnapshot? last;
        decimal spent;
        lock (_plugin.DeepSeek)
        {
            last = _plugin.DeepSeek.Last;
            spent = _plugin.DeepSeek.Spent(_period, DateTimeOffset.Now);
        }
        if (last == null)
        {
            _body.Children.Add(Ui.Line("DeepSeek", "—", _plugin.DeepSeekError ?? "читаю баланс…"));
            return;
        }
        string note = $"баланс {Format.Money(last.Total, last.Currency)}" + (_plugin.DeepSeekError != null ? " · " + _plugin.DeepSeekError : "");
        _body.Children.Add(Ui.Line("DeepSeek", Format.Money(spent, last.Currency), note,
            last.Total <= 1 ? Look.Bad : null));
    }

    /// <summary>claude-opus-4-5-20251101 → opus-4-5; gpt-5.1-codex → gpt-5.1-codex.</summary>
    private static string Model(string m)
    {
        if (m.Length == 0) return "?";
        string s = m.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ? m[7..] : m;
        int dash = s.LastIndexOf('-');
        if (dash > 0 && s.Length - dash - 1 == 8 && s[(dash + 1)..].All(char.IsDigit)) s = s[..dash]; // дата сборки
        return s;
    }

    /// <summary>Маленький столбчатый график по дням за 14 дней (сегодня — справа).</summary>
    private static FrameworkElement Spark(long[] daily)
    {
        const double h = 18;
        long max = Math.Max(1, daily.Max());
        var grid = new Grid { Height = h, Margin = new Thickness(0, 2, 0, 6), ToolTip = "по дням за 14 дней, сегодня — справа" };
        for (int i = 0; i < daily.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Rectangle
            {
                Height = daily[i] == 0 ? 1.5 : Math.Max(2, h * daily[i] / max),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1, 0, 1, 0),
                RadiusX = 1,
                RadiusY = 1,
                Fill = i == daily.Length - 1 ? Look.Accent : Look.Sub,
                Opacity = daily[i] == 0 ? 0.25 : i == daily.Length - 1 ? 1 : 0.55,
            };
            Grid.SetColumn(bar, i);
            grid.Children.Add(bar);
        }
        return grid;
    }
}

/// <summary>Ключ API DeepSeek — с проверкой баланса.</summary>
internal sealed class UsageSettingsWindow : Window
{
    public UsageSettingsWindow(TokenUsagePlugin plugin, string folder)
    {
        UsageSettings s = plugin.Settings;
        Title = "Расход токенов — настройки";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x26));
        Foreground = Look.Text;
        FontFamily = Look.Font;

        var p = new StackPanel { Margin = new Thickness(18) };
        p.Children.Add(Look.T("Ключ API DeepSeek" + (s.HasDeepSeek ? " (сохранён — оставьте пустым, чтобы не менять)" : ""), 12.5));
        var key = new PasswordBox
        {
            Margin = new Thickness(0, 3, 0, 8), Padding = new Thickness(6, 4, 6, 4),
            Background = Look.Tile, Foreground = Look.Text, CaretBrush = Brushes.White, BorderBrush = Look.Sub,
        };
        p.Children.Add(key);
        var remove = new CheckBox { Content = "Отключить DeepSeek (удалить ключ)", Foreground = Look.Text, Margin = new Thickness(0, 2, 0, 4), Visibility = s.HasDeepSeek ? Visibility.Visible : Visibility.Collapsed };
        p.Children.Add(remove);
        TextBlock hint = Look.Wrap("Ключ создаётся на platform.deepseek.com → API keys. DeepSeek по ключу отдаёт только баланс, поэтому плагин " +
                                   "раз в 15 минут записывает его и считает траты по тому, насколько он уменьшился (пополнения не в счёт). " +
                                   "Ключ хранится зашифрованным для вашей учётной записи Windows.\n\n" +
                                   "Claude Code и Codex настраивать не нужно: плагин сам читает их журналы на этом компьютере.", 11.5);
        hint.Margin = new Thickness(0, 6, 0, 8);
        p.Children.Add(hint);
        TextBlock result = Look.Wrap("", 12, sub: false);
        p.Children.Add(result);

        var test = new Button { Content = "Проверить", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 10, 8, 0) };
        test.Click += async (_, _) =>
        {
            string k = key.Password.Trim().Length > 0 ? key.Password.Trim() : s.DeepSeekKey;
            if (k.Length == 0)
            {
                result.Text = "Вставьте ключ.";
                return;
            }
            result.Foreground = Look.Sub;
            result.Text = "Спрашиваю DeepSeek…";
            try
            {
                BalanceSnapshot b = await DeepSeekClient.BalanceAsync(k);
                result.Foreground = Look.Good;
                result.Text = "Работает: на балансе " + Format.Money(b.Total, b.Currency) + ".";
            }
            catch (Exception ex)
            {
                result.Foreground = Look.Bad;
                result.Text = ex is InvalidOperationException ? ex.Message : "DeepSeek не отвечает: " + ex.Message;
            }
        };
        var save = new Button { Content = "Сохранить", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 10, 0, 0), IsDefault = true };
        save.Click += (_, _) =>
        {
            try
            {
                string old = s.DeepSeekKey;
                if (remove.IsChecked == true) s.DeepSeekKey = "";
                else if (key.Password.Trim().Length > 0 && key.Password.Trim() != old) s.DeepSeekKey = key.Password.Trim();
                s.Save(folder);
                if (s.DeepSeekKey != old) plugin.DeepSeekKeyChanged();
                DialogResult = true;
            }
            catch (Exception ex)
            {
                result.Foreground = Look.Bad;
                result.Text = "Не сохранилось: " + ex.Message;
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
}
