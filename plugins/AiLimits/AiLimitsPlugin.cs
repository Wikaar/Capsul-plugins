using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CapsulDock.Plugins;
using CapsulPlugins;

namespace AiLimitsPlugin;

/// <summary>Последнее прочитанное по одному сервису: лимиты или причина, почему их нет.</summary>
internal sealed class LimitState
{
    public ServiceLimits? Limits { get; set; }
    public string? Error { get; set; }
    public DateTime ReadAt { get; set; }
}

/// <summary>Настройки плагина (plugins-data\ai-limits\settings.json).</summary>
internal sealed class LimitsSettings
{
    /// <summary>Карточка над глазами дока, когда окно лимита перевалило за 80% и за 95%.</summary>
    public bool Alerts { get; set; } = true;

    public static LimitsSettings Load(string folder)
    {
        try
        {
            string path = Path.Combine(folder, "settings.json");
            if (File.Exists(path)) return JsonSerializer.Deserialize<LimitsSettings>(File.ReadAllText(path)) ?? new LimitsSettings();
        }
        catch
        {
            // испорчен — по умолчанию
        }
        return new LimitsSettings();
    }

    public void Save(string folder)
    {
        try
        {
            File.WriteAllText(Path.Combine(folder, "settings.json"), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // не страшно
        }
    }
}

/// <summary>
/// Лимиты подписок в Доке: Claude Code (Pro/Max) и ChatGPT для Codex — окно 5 часов и неделя, сколько израсходовано
/// и когда сброс. Голосом и в чате («какие лимиты», «лимиты клода», «лимиты кодекса»), виджетом «Лимиты ИИ»,
/// инструментом мозга ai_limits и карточкой, когда окно перевалило за 80% и 95%.
/// </summary>
public sealed class AiLimitsPlugin : ICapsulPlugin
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    /// <summary>Не спрашивать сервис чаще (у Claude на этот адрес свой ограничитель).</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(90);

    private IPluginHost? _host;
    private LimitsSettings _settings = new();
    private DispatcherTimer? _watch;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _alerted = new();

    internal LimitState Claude { get; } = new();
    internal LimitState Codex { get; } = new();
    internal LimitsSettings Settings => _settings;

    public string Id => "ai-limits";
    public string Name => "Лимиты ИИ";
    public string Description => "Лимиты подписок Claude Code и ChatGPT (Codex): окно 5 часов и неделя, когда сброс — голосом, виджетом и для мозга.";

    /// <summary>Свежие цифры — виджеты перерисовываются (вызывается в потоке окна).</summary>
    internal event Action? Updated;

    public void Start(IPluginHost host)
    {
        _host = host;
        _settings = LimitsSettings.Load(host.DataFolder);

        host.AddCommand(new[] { "какие лимиты", "лимиты", "что с лимитами", "сколько осталось лимитов", "лимиты ии", "покажи лимиты" },
            _ => AnswerAsync("all"), "Лимиты Claude Code и Codex");
        host.AddCommand(new[] { "лимиты клода", "лимиты claude", "лимит клода", "сколько осталось у клода", "лимиты claude code", "лимиты клод код" },
            _ => AnswerAsync("claude"), "Лимиты Claude Code");
        host.AddCommand(new[] { "лимиты кодекса", "лимиты codex", "лимит кодекса", "лимиты chatgpt", "лимиты чат gpt", "лимиты чатгпт", "сколько осталось у кодекса" },
            _ => AnswerAsync("codex"), "Лимиты ChatGPT · Codex");

        host.AddBrainTool("ai_limits",
            "Лимиты подписок пользователя: Claude Code (Pro/Max) и ChatGPT для Codex — сколько процентов израсходовано " +
            "в окне 5 часов и за неделю и когда сброс. Вызывай, когда спрашивают про лимиты, остаток или сброс у Claude, Claude Code, Codex или ChatGPT. " +
            "Лимиты обычного чата ChatGPT нигде не публикуются — их нет.",
            new Dictionary<string, string> { ["service"] = "claude, codex или all" },
            async args => await AnswerAsync(args.TryGetValue("service", out string? s) ? s : "all") ?? "");

        host.AddWidget("limits", "Лимиты ИИ", () => new LimitsWidget(this));

        // фоновая проверка — для карточек о том, что лимит кончается
        _watch = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _watch.Tick += async (_, _) => await RefreshAsync();
        _watch.Start();
        _ = RefreshAsync();
        host.Log("запущен");
    }

    public void Stop()
    {
        _watch?.Stop();
        _watch = null;
    }

    internal void SetAlerts(bool on)
    {
        _settings.Alerts = on;
        if (_host != null) _settings.Save(_host.DataFolder);
    }

    /// <summary>Прочитать оба сервиса (если цифрам больше 90 секунд или force).</summary>
    internal async Task RefreshAsync(bool force = false)
    {
        if (!await _gate.WaitAsync(0)) return; // уже читаем
        try
        {
            Task a = ReadAsync(Claude, () => new ClaudeLimitsReader(Http).ReadAsync(), force);
            Task b = ReadAsync(Codex, () => new CodexLimitsReader(Http).ReadAsync(), force);
            await Task.WhenAll(a, b);
        }
        finally
        {
            _gate.Release();
        }
        CheckAlerts();
        Updated?.Invoke();
    }

    private async Task ReadAsync(LimitState state, Func<Task<ServiceLimits>> read, bool force)
    {
        if (!force && DateTime.Now - state.ReadAt < Fresh) return;
        try
        {
            state.Limits = await read();
            state.Error = null;
        }
        catch (Exception ex)
        {
            state.Error = ex is LimitsException ? ex.Message : ex is HttpRequestException or TaskCanceledException ? "нет связи" : ex.Message;
            _host?.Log("ошибка: " + ex.Message);
        }
        state.ReadAt = DateTime.Now;
    }

    /// <summary>Окно перевалило за 80% или 95% — одна карточка на окно до его сброса.</summary>
    private void CheckAlerts()
    {
        if (!_settings.Alerts || _host == null) return;
        DateTimeOffset now = DateTimeOffset.Now;
        foreach (ServiceLimits l in new[] { Claude.Limits, Codex.Limits }.OfType<ServiceLimits>())
        foreach (LimitWindow w in l.Windows)
        {
            double used = Used(w, now);
            foreach (int level in new[] { 95, 80 })
            {
                if (used < level) continue;
                string key = $"{l.Service}|{w.Key}|{w.ResetsAt:O}|{level}";
                if (_alerted.Add(key))
                    _host.Notify(Name, $"{l.Service}: {w.Title.ToLowerInvariant()} — израсходовано {Format.Percent(used)}" +
                                       (w.ResetsAt != null ? $", сброс {Format.Until(w.ResetsAt, now)}" : ""));
                break; // за 95 — карточку за 80 уже не показываем
            }
        }
    }

    /// <summary>Сколько израсходовано сейчас: если время сброса прошло, окно уже обнулилось.</summary>
    internal static double Used(LimitWindow w, DateTimeOffset now) => w.ResetsAt != null && w.ResetsAt <= now ? 0 : w.UsedPercent;

    // ---------- что сказать ----------

    private async Task<string?> AnswerAsync(string service)
    {
        await RefreshAsync();
        service = (service ?? "all").Trim().ToLowerInvariant();
        bool all = service is "" or "all";
        var parts = new List<string>();
        if (all || service.Contains("claude") || service.Contains("клод")) parts.Add(Say("Claude Code", Claude));
        if (all || service.Contains("codex") || service.Contains("кодекс") || service.Contains("gpt") || service.Contains("чат"))
            parts.Add(Say("Codex", Codex));
        if (parts.Count == 0) parts.Add(Say("Claude Code", Claude) + " " + Say("Codex", Codex));
        return string.Join(" ", parts);
    }

    internal static string Say(string name, LimitState s)
    {
        if (s.Limits == null) return $"{name}: {s.Error ?? "ещё не прочитал"}.";
        DateTimeOffset now = DateTimeOffset.Now;
        var bits = new List<string>();
        foreach (LimitWindow w in s.Limits.Windows)
        {
            double used = Used(w, now);
            string title = w.Key switch
            {
                "5h" => "за пять часов",
                "week" => "за неделю",
                _ => w.Title.ToLowerInvariant(),
            };
            string reset = w.ResetsAt != null && used > 0 ? ", сброс " + Format.SpokenUntil(w.ResetsAt, now) : "";
            long pct = (long)Math.Round(used);
            bits.Add($"{title} израсходовано {pct} {Format.Plural(pct, "процент", "процента", "процентов")}{reset}");
        }
        string old = s.Limits.Source != "онлайн" ? $" (по журналу на {s.Limits.At.ToLocalTime():HH:mm})" : "";
        return $"{name}{old}: {string.Join("; ", bits)}.";
    }
}
