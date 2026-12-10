using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CapsulDock.Plugins;
using CapsulPlugins;

namespace TokenUsagePlugin;

/// <summary>
/// Расход токенов в Доке: Claude Code и Codex — по их журналам на этом компьютере, ChatGPT в Капсулке — по журналу
/// её Codex, DeepSeek — по балансу (траты в деньгах). Сегодня, за 7 дней и за месяц — голосом и в чате
/// («сколько токенов сегодня», «расход токенов за неделю», «баланс дипсик»), виджетом «Расход токенов»
/// и инструментом мозга token_usage.
/// </summary>
public sealed class TokenUsagePlugin : ICapsulPlugin
{
    private IPluginHost? _host;
    private UsageSettings _settings = new();
    private readonly LogScanner _scanner = new();
    private DeepSeekLedger _deepSeek = new();
    private DispatcherTimer? _timer;
    private int _scanning;
    private DateTime _balanceAt;

    public string Id => "token-usage";
    public string Name => "Расход токенов";
    public string Description => "Сколько токенов ушло на Claude Code и Codex (и ChatGPT в Капсулке) сегодня, за неделю и за месяц; траты и баланс DeepSeek.";

    internal UsageSettings Settings => _settings;
    internal LogScanner Scanner => _scanner;
    internal DeepSeekLedger DeepSeek => _deepSeek;
    internal string? DeepSeekError { get; private set; }

    /// <summary>Счёт обновился — виджеты перерисовываются.</summary>
    internal event Action? Updated;

    private string DeepSeekFile => Path.Combine(_host!.DataFolder, "deepseek-balance.json");

    public void Start(IPluginHost host)
    {
        _host = host;
        _settings = UsageSettings.Load(host.DataFolder);
        LoadDeepSeek();

        host.AddCommand(new[] { "расход токенов", "сколько токенов сегодня", "сколько токенов потратил", "сколько я потратил токенов", "токены сегодня", "сколько ушло токенов" },
            _ => AnswerAsync(Period.Today), "Токены за сегодня");
        host.AddCommand(new[] { "расход токенов за неделю", "сколько токенов за неделю", "токены за неделю" },
            _ => AnswerAsync(Period.Week), "Токены за 7 дней");
        host.AddCommand(new[] { "расход токенов за месяц", "сколько токенов за месяц", "токены за месяц" },
            _ => AnswerAsync(Period.Month), "Токены за месяц");
        host.AddCommand(new[] { "баланс дипсик", "баланс deepseek", "сколько денег на дипсик", "что с дипсиком", "расход дипсик" },
            async _ =>
            {
                await RefreshAsync(force: true);
                return SayDeepSeek(Period.Today, always: true);
            }, "Баланс и траты DeepSeek");
        host.AddCommand(new[] { "настрой расход токенов", "настрой дипсик", "ключ дипсик" }, _ =>
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(OpenSettings));
            return Task.FromResult<string?>("Открываю настройки расхода токенов, сэр.");
        });

        host.AddBrainTool("token_usage",
            "Расход токенов пользователя: Claude Code, Codex и ChatGPT в Капсулке (по журналам на этом компьютере) — вход, выход, кэш, " +
            "по моделям; DeepSeek — потрачено денег и баланс. Вызывай, когда спрашивают, сколько токенов или денег ушло на ИИ.",
            new Dictionary<string, string> { ["period"] = "today, week или month" },
            async args =>
            {
                Period p = (args.TryGetValue("period", out string? v) ? v : "").Trim().ToLowerInvariant() switch
                {
                    "week" or "7d" or "неделя" => Period.Week,
                    "month" or "месяц" => Period.Month,
                    _ => Period.Today,
                };
                await RefreshAsync();
                return Report(p);
            });

        host.AddWidget("usage", "Расход токенов", () => new UsageWidget(this));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();
        _ = RefreshAsync(force: true);
        host.Log("запущен" + (_settings.HasDeepSeek ? ", DeepSeek подключён" : ""));
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    internal void OpenSettings()
    {
        var w = new UsageSettingsWindow(this, _host!.DataFolder);
        if (w.ShowDialog() == true) _ = RefreshAsync(force: true);
    }

    /// <summary>Дочитать журналы (в фоне) и раз в 15 минут — баланс DeepSeek.</summary>
    internal async Task RefreshAsync(bool force = false)
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        try
        {
            if (force || DateTime.Now - _scanner.LastScan > TimeSpan.FromSeconds(30))
                await Task.Run(_scanner.Scan);
            if (_settings.HasDeepSeek && (force || DateTime.Now - _balanceAt > TimeSpan.FromMinutes(15)))
                await ReadDeepSeekAsync();
        }
        catch (Exception ex)
        {
            _host?.Log("ошибка: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _scanning, 0);
        }
        Updated?.Invoke();
    }

    private async Task ReadDeepSeekAsync()
    {
        _balanceAt = DateTime.Now;
        try
        {
            BalanceSnapshot s = await DeepSeekClient.BalanceAsync(_settings.DeepSeekKey);
            lock (_deepSeek)
            {
                _deepSeek.Add(s);
                _deepSeek.Trim(DateTimeOffset.Now);
                File.WriteAllText(DeepSeekFile, JsonSerializer.Serialize(_deepSeek));
            }
            DeepSeekError = null;
        }
        catch (Exception ex)
        {
            DeepSeekError = ex is InvalidOperationException ? ex.Message : "DeepSeek не отвечает";
            _host?.Log("DeepSeek: " + ex.Message);
        }
    }

    private void LoadDeepSeek()
    {
        try
        {
            if (File.Exists(DeepSeekFile)) _deepSeek = JsonSerializer.Deserialize<DeepSeekLedger>(File.ReadAllText(DeepSeekFile)) ?? new DeepSeekLedger();
        }
        catch
        {
            _deepSeek = new DeepSeekLedger();
        }
    }

    /// <summary>Ключ поменяли — старые снимки баланса к новому ключу не относятся.</summary>
    internal void DeepSeekKeyChanged()
    {
        lock (_deepSeek)
        {
            _deepSeek.Snapshots.Clear();
            try { File.Delete(DeepSeekFile); } catch { }
        }
        _balanceAt = default;
        DeepSeekError = null;
    }

    // ---------- что сказать ----------

    internal static readonly (string source, string name)[] Sources =
    {
        (LogScanner.Claude, "Claude Code"),
        (LogScanner.Codex, "Codex"),
        (LogScanner.Capsul, "ChatGPT в Капсулке"),
    };

    internal static string PeriodName(Period p) => p switch
    {
        Period.Today => "Сегодня",
        Period.Week => "За 7 дней",
        _ => "В этом месяце",
    };

    private async Task<string?> AnswerAsync(Period p)
    {
        await RefreshAsync();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        var parts = new List<string>();
        foreach ((string source, string name) in Sources)
        {
            TokenCounts t = _scanner.Read(l => l.Sum(source, p, today));
            if (!t.IsEmpty) parts.Add($"{name} — {Format.SpokenTokens(t.Total)}");
        }
        string ds = SayDeepSeek(p, always: false);
        if (parts.Count == 0 && ds.Length == 0)
            return $"{PeriodName(p)} токены не тратились" + (_scanner.Has(LogScanner.Claude) || _scanner.Has(LogScanner.Codex) ? "." : ": журналов Claude Code и Codex на этом компьютере нет.");
        string tokens = parts.Count > 0 ? $"{PeriodName(p)}: {string.Join(", ", parts)}." : "";
        return (tokens + " " + ds).Trim();
    }

    private string SayDeepSeek(Period p, bool always)
    {
        if (!_settings.HasDeepSeek) return always ? "DeepSeek не подключён — скажите «настрой дипсик» и вставьте ключ API." : "";
        BalanceSnapshot? last;
        decimal spent;
        lock (_deepSeek)
        {
            last = _deepSeek.Last;
            spent = _deepSeek.Spent(p, DateTimeOffset.Now);
        }
        if (last == null) return always ? "DeepSeek: " + (DeepSeekError ?? "баланс ещё не прочитан") + "." : "";
        if (!always && spent == 0) return "";
        string when = p switch { Period.Today => "сегодня", Period.Week => "за неделю", _ => "в этом месяце" };
        return $"На DeepSeek {when} потрачено {Format.SpokenMoney(spent, last.Currency)}, на балансе {Format.SpokenMoney(last.Total, last.Currency)}.";
    }

    /// <summary>Подробно для мозга: по источникам и моделям, вход/выход/кэш.</summary>
    private string Report(Period p)
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        var lines = new List<string> { PeriodName(p) + ":" };
        foreach ((string source, string name) in Sources)
        {
            (TokenCounts t, List<(string model, TokenCounts tokens)> models) = _scanner.Read(l => (l.Sum(source, p, today), l.Models(source, p, today)));
            if (t.IsEmpty) continue;
            lines.Add($"{name}: всего {t.Total:N0} токенов (вход {t.Input:N0}, выход {t.Output:N0}, кэш {t.Cache:N0}), ответов {t.Calls}; " +
                      "по моделям: " + string.Join(", ", models.Take(4).Select(m => $"{(m.model.Length > 0 ? m.model : "?")} {m.tokens.Total:N0}")));
        }
        if (lines.Count == 1) lines.Add("токены Claude Code, Codex и Капсулки не тратились");
        string ds = SayDeepSeek(p, always: true);
        if (_settings.HasDeepSeek) lines.Add(ds + " Токены DeepSeek по ключу не показывает — только деньги.");
        return string.Join("\n", lines);
    }
}
