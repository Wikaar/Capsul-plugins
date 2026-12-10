using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CapsulPlugins;

namespace AiLimitsPlugin;

/// <summary>
/// Виджет «Лимиты ИИ»: Claude Code и ChatGPT · Codex — полоски «5 часов» и «Неделя» (жёлтая от 75%, красная от 90%)
/// и когда сброс. Обновляется раз в 2 минуты, пока виден; ⟳ — сейчас. Правая кнопка — карточки о лимитах вкл/выкл.
/// </summary>
internal sealed class LimitsWidget : StackPanel
{
    private readonly AiLimitsPlugin _plugin;
    private readonly StackPanel _body = new();
    private readonly TextBlock _status;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(2) };
    /// <summary>Время до сброса тикает и без нового запроса.</summary>
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };

    public LimitsWidget(AiLimitsPlugin plugin)
    {
        _plugin = plugin;
        Width = 300;
        Button refresh = Ui.Glyph("", () => _ = _plugin.RefreshAsync(force: true), "Обновить");
        Children.Add(Ui.Header("Лимиты ИИ", out _status, refresh));
        Children.Add(_body);

        var menu = new ContextMenu();
        var alerts = new MenuItem { Header = "Предупреждать при 80% и 95%", IsCheckable = true };
        menu.Opened += (_, _) => alerts.IsChecked = _plugin.Settings.Alerts;
        alerts.Click += (_, _) => _plugin.SetAlerts(alerts.IsChecked);
        menu.Items.Add(alerts);
        ContextMenu = menu;

        _timer.Tick += (_, _) => _ = _plugin.RefreshAsync();
        _clock.Tick += (_, _) => Render();
        Loaded += (_, _) =>
        {
            _plugin.Updated += OnUpdated;
            _timer.Start();
            _clock.Start();
            _ = _plugin.RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _plugin.Updated -= OnUpdated;
            _timer.Stop();
            _clock.Stop();
        };
        Render();
    }

    private void OnUpdated() => Dispatcher.BeginInvoke(new Action(Render));

    private void Render()
    {
        _body.Children.Clear();
        DateTimeOffset now = DateTimeOffset.Now;
        Service("Claude Code", _plugin.Claude, now);
        Service("ChatGPT · Codex", _plugin.Codex, now);
        DateTime last = _plugin.Claude.ReadAt > _plugin.Codex.ReadAt ? _plugin.Claude.ReadAt : _plugin.Codex.ReadAt;
        _status.Text = last == default ? "Загружаю…" : "обновлено в " + last.ToString("HH:mm");
    }

    private void Service(string name, LimitState s, DateTimeOffset now)
    {
        string plan = s.Limits?.Plan is { Length: > 0 } p ? " · " + Plan(p) : "";
        _body.Children.Add(Ui.Section(name + plan));
        if (s.Limits == null)
        {
            TextBlock t = Look.Wrap(s.Error ?? "читаю…", 11.5);
            t.Margin = new Thickness(0, 2, 0, 4);
            if (s.Error != null) t.Foreground = Look.Bad;
            _body.Children.Add(t);
            return;
        }
        foreach (LimitWindow w in s.Limits.Windows)
        {
            double used = AiLimitsPlugin.Used(w, now);
            string reset = w.ResetsAt == null ? "" : used == 0 && w.ResetsAt <= now ? "сброшен" : "сброс " + Format.Until(w.ResetsAt, now);
            _body.Children.Add(Ui.Bar(w.Title, used, Format.Percent(used), reset));
        }
        if (s.Limits.Source != "онлайн")
            _body.Children.Add(Look.T($"{s.Limits.Source}, {s.Limits.At.ToLocalTime():dd.MM HH:mm}", 11, sub: true));
        else if (s.Error != null)
            _body.Children.Add(Look.T("последнее обновление не удалось: " + s.Error, 11, sub: true));
    }

    private static string Plan(string p) => p.ToLowerInvariant() switch
    {
        "max" => "Max",
        "pro" => "Pro",
        "plus" => "Plus",
        "team" => "Team",
        "enterprise" => "Enterprise",
        "free" => "Free",
        _ => p,
    };
}
