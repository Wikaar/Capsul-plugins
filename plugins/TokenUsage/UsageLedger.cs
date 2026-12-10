using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace TokenUsagePlugin;

/// <summary>Период для сводки.</summary>
public enum Period
{
    Today,
    Week,
    Month,
}

/// <summary>
/// Счёт токенов по источникам («claude», «codex», «capsul») и дням (местная дата) с разбивкой по моделям.
/// Храним только последние 40 дней — их хватает на «сегодня», «7 дней» и «этот месяц». Без WPF — проверяется тестами.
/// </summary>
public sealed class UsageLedger
{
    public const int KeepDays = 40;

    private readonly Dictionary<(string source, DateOnly day, string model), TokenCounts> _cells = new();

    public void Clear() => _cells.Clear();

    public void Add(string source, UsageRecord r, TimeZoneInfo? zone = null)
    {
        DateOnly day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(r.At, zone ?? TimeZoneInfo.Local).DateTime);
        var key = (source, day, r.Model);
        _cells.TryGetValue(key, out TokenCounts t);
        t.Add(r.Tokens);
        _cells[key] = t;
    }

    /// <summary>Убрать дни старше KeepDays.</summary>
    public void Trim(DateOnly today)
    {
        DateOnly cut = today.AddDays(-KeepDays);
        foreach (var k in _cells.Keys.Where(k => k.day < cut).ToList()) _cells.Remove(k);
    }

    /// <summary>Первый день периода (включительно).</summary>
    public static DateOnly From(Period p, DateOnly today) => p switch
    {
        Period.Today => today,
        Period.Week => today.AddDays(-6),
        _ => new DateOnly(today.Year, today.Month, 1),
    };

    public TokenCounts Sum(string source, Period p, DateOnly today)
    {
        DateOnly from = From(p, today);
        var t = new TokenCounts();
        foreach (var (k, v) in _cells)
            if (k.source == source && k.day >= from && k.day <= today) t.Add(v);
        return t;
    }

    /// <summary>Модели источника за период, самые расходные первыми.</summary>
    public List<(string model, TokenCounts tokens)> Models(string source, Period p, DateOnly today)
    {
        DateOnly from = From(p, today);
        var m = new Dictionary<string, TokenCounts>();
        foreach (var (k, v) in _cells)
        {
            if (k.source != source || k.day < from || k.day > today) continue;
            m.TryGetValue(k.model, out TokenCounts t);
            t.Add(v);
            m[k.model] = t;
        }
        return m.OrderByDescending(x => x.Value.Total).Select(x => (x.Key, x.Value)).ToList();
    }

    /// <summary>По дням за последние n дней (для полоски-графика), старые первыми.</summary>
    public long[] Daily(string source, int days, DateOnly today)
    {
        var a = new long[days];
        foreach (var (k, v) in _cells)
        {
            if (k.source != source) continue;
            int i = days - 1 - (today.DayNumber - k.day.DayNumber);
            if (i >= 0 && i < days) a[i] += v.Total;
        }
        return a;
    }
}

/// <summary>Снимок баланса DeepSeek.</summary>
public sealed class BalanceSnapshot
{
    public DateTimeOffset At { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = "USD";

    /// <summary>
    /// Ответ: is_available и balance_infos — по валютам (CNY, USD), суммы строками: total_balance, granted_balance, topped_up_balance.
    /// Берём доллары, если есть, иначе первую валюту.
    /// </summary>
    public static BalanceSnapshot Parse(string json, DateTimeOffset now)
    {
        JsonArray infos = JsonNode.Parse(json)?["balance_infos"] as JsonArray ?? throw new FormatException("в ответе нет баланса");
        JsonNode? pick = infos.FirstOrDefault(i => i?["currency"]?.ToString() == "USD") ?? infos.FirstOrDefault();
        if (pick == null) throw new FormatException("в ответе нет баланса");
        string raw = pick["total_balance"]?.ToString() ?? "0";
        if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal total)) throw new FormatException("баланс не число: " + raw);
        return new BalanceSnapshot { At = now, Total = total, Currency = pick["currency"]?.ToString() ?? "USD" };
    }
}

/// <summary>
/// Траты DeepSeek по балансу: API DeepSeek отдаёт только остаток, поэтому раз в 15 минут записываем снимок
/// и считаем потраченное как сумму падений баланса. Рост баланса — пополнение, его пропускаем.
/// Так видны траты из любых программ на этом ключе, но не токены — их DeepSeek по ключу не показывает.
/// </summary>
public sealed class DeepSeekLedger
{
    public List<BalanceSnapshot> Snapshots { get; set; } = new();

    public BalanceSnapshot? Last => Snapshots.Count > 0 ? Snapshots[^1] : null;

    /// <summary>Добавить снимок; одинаковый подряд — только обновляет время последнего (файл не пухнет).</summary>
    public void Add(BalanceSnapshot s)
    {
        if (Snapshots.Count >= 2 && Snapshots[^1].Total == s.Total && Snapshots[^2].Total == s.Total && Snapshots[^1].Currency == s.Currency)
        {
            Snapshots[^1].At = s.At;
            return;
        }
        Snapshots.Add(s);
    }

    public void Trim(DateTimeOffset now) => Snapshots.RemoveAll(s => s.At < now.AddDays(-UsageLedger.KeepDays));

    /// <summary>Потрачено с момента from: сумма падений баланса между соседними снимками (в валюте последнего снимка).</summary>
    public decimal Spent(DateTimeOffset from)
    {
        string? currency = Last?.Currency;
        decimal spent = 0;
        for (int i = 1; i < Snapshots.Count; i++)
        {
            BalanceSnapshot a = Snapshots[i - 1], b = Snapshots[i];
            if (b.At < from || a.Currency != currency || b.Currency != currency) continue;
            if (b.Total < a.Total) spent += a.Total - b.Total;
        }
        return spent;
    }

    public decimal Spent(Period p, DateTimeOffset now)
    {
        DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
        DateOnly from = UsageLedger.From(p, today);
        DateTime start = from.ToDateTime(TimeOnly.MinValue);
        return Spent(new DateTimeOffset(start, TimeZoneInfo.Local.GetUtcOffset(start)));
    }
}
