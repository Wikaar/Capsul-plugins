using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace AiLimitsPlugin;

/// <summary>Одно окно лимита: «5 часов» или «Неделя», сколько процентов израсходовано и когда сброс.</summary>
public sealed record LimitWindow(string Key, string Title, double UsedPercent, DateTimeOffset? ResetsAt, int? WindowMinutes);

/// <summary>Лимиты одного сервиса (Claude Code или ChatGPT/Codex) на момент чтения.</summary>
public sealed class ServiceLimits
{
    public string Service { get; init; } = "";
    public List<LimitWindow> Windows { get; init; } = new();
    /// <summary>Тариф, если сервис его сообщил: «max», «plus», «pro».</summary>
    public string? Plan { get; init; }
    /// <summary>Откуда цифры: «онлайн» или «из журнала Codex».</summary>
    public string Source { get; init; } = "";
    /// <summary>Когда цифры были верны (для журнала — время последней записи в нём).</summary>
    public DateTimeOffset At { get; init; }

    public LimitWindow? Short => Windows.FirstOrDefault(w => w.Key == "5h");
    public LimitWindow? Week => Windows.FirstOrDefault(w => w.Key == "week");
}

/// <summary>Разбор ответов о лимитах. Без сети и файлов — проверяется тестами.</summary>
public static class LimitParsers
{
    /// <summary>
    /// Claude: ответ api.anthropic.com/api/oauth/usage — five_hour, seven_day, seven_day_opus, seven_day_sonnet,
    /// у каждого utilization (проценты 0–100) и resets_at (ISO 8601). Окна, которых нет (null), пропускаем.
    /// </summary>
    public static ServiceLimits ParseClaude(string json, DateTimeOffset now)
    {
        JsonNode root = JsonNode.Parse(json) ?? throw new FormatException("пустой ответ");
        var windows = new List<LimitWindow>();
        void Add(string field, string key, string title, int minutes)
        {
            if (root[field] is not JsonObject o) return;
            double? used = Number(o["utilization"]);
            if (used == null) return;
            windows.Add(new LimitWindow(key, title, Clamp(used.Value), Time(o["resets_at"]), minutes));
        }
        Add("five_hour", "5h", "5 часов", 300);
        Add("seven_day", "week", "Неделя", 10080);
        Add("seven_day_opus", "week-opus", "Неделя · Opus", 10080);
        Add("seven_day_sonnet", "week-sonnet", "Неделя · Sonnet", 10080);
        if (windows.Count == 0) throw new FormatException("в ответе нет лимитов");
        return new ServiceLimits { Service = "Claude Code", Windows = windows, Source = "онлайн", At = now };
    }

    /// <summary>
    /// ChatGPT/Codex: ответ chatgpt.com/backend-api/wham/usage — rate_limit.primary_window / secondary_window
    /// (used_percent, limit_window_seconds, reset_at в секундах Unix или reset_after_seconds) и plan_type.
    /// Понимает и форму, которую Codex пишет в журнал (rate_limits.primary / secondary).
    /// </summary>
    public static ServiceLimits ParseCodexUsage(string json, DateTimeOffset now)
    {
        JsonNode root = JsonNode.Parse(json) ?? throw new FormatException("пустой ответ");
        JsonNode? limits = root["rate_limit"] ?? root["rateLimit"] ?? root["rate_limits"] ?? root["rateLimits"];
        if (limits == null) throw new FormatException("в ответе нет лимитов");
        List<LimitWindow> windows = Windows(limits, now);
        if (windows.Count == 0) throw new FormatException("в ответе нет лимитов");
        return new ServiceLimits
        {
            Service = "ChatGPT · Codex", Windows = windows, Plan = Text(root["plan_type"] ?? root["planType"] ?? limits["plan_type"]),
            Source = "онлайн", At = now,
        };
    }

    /// <summary>
    /// Строка журнала Codex (sessions/…/rollout-*.jsonl): событие token_count с payload.rate_limits.
    /// Время сброса — resets_at (секунды Unix); у старых версий — resets_in_seconds от времени строки.
    /// Не то событие — null.
    /// </summary>
    public static ServiceLimits? ParseCodexLogLine(string line)
    {
        if (!line.Contains("rate_limits", StringComparison.Ordinal)) return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch
        {
            return null;
        }
        JsonNode? payload = root?["payload"];
        if (payload?["type"]?.ToString() != "token_count" || payload["rate_limits"] is not JsonObject limits) return null;
        DateTimeOffset at = Time(root!["timestamp"]) ?? DateTimeOffset.UtcNow;
        List<LimitWindow> windows = Windows(limits, at);
        if (windows.Count == 0) return null;
        return new ServiceLimits
        {
            Service = "ChatGPT · Codex", Windows = windows, Plan = Text(limits["plan_type"]), Source = "из журнала Codex", At = at,
        };
    }

    /// <summary>Окна primary (обычно 5 часов) и secondary (обычно неделя) в любой из известных форм.</summary>
    private static List<LimitWindow> Windows(JsonNode limits, DateTimeOffset at)
    {
        var list = new List<LimitWindow>();
        foreach ((string a, string b, string c) in new[] { ("primary_window", "primaryWindow", "primary"), ("secondary_window", "secondaryWindow", "secondary") })
        {
            if ((limits[a] ?? limits[b] ?? limits[c]) is not JsonObject w) continue;
            double? used = Number(w["used_percent"] ?? w["usedPercent"]);
            if (used == null) continue;
            int? minutes = null;
            if (Number(w["window_minutes"] ?? w["windowMinutes"] ?? w["window_duration_mins"] ?? w["windowDurationMins"]) is double m) minutes = (int)Math.Round(m);
            else if (Number(w["limit_window_seconds"] ?? w["limitWindowSeconds"]) is double s) minutes = (int)Math.Ceiling(s / 60);
            DateTimeOffset? reset = Time(w["resets_at"] ?? w["reset_at"] ?? w["resetsAt"] ?? w["resetAt"]);
            if (reset == null && Number(w["resets_in_seconds"] ?? w["reset_after_seconds"] ?? w["resetAfterSeconds"]) is double after)
                reset = at.AddSeconds(after);
            bool primary = c == "primary";
            (string key, string title) = WindowName(minutes, primary);
            list.Add(new LimitWindow(key, title, Clamp(used.Value), reset, minutes));
        }
        return list;
    }

    /// <summary>300 минут — «5 часов», 10080 — «Неделя»; другое — как есть.</summary>
    public static (string key, string title) WindowName(int? minutes, bool primary) => minutes switch
    {
        null => primary ? ("5h", "5 часов") : ("week", "Неделя"),
        >= 280 and <= 320 => ("5h", "5 часов"),
        >= 10000 and <= 10200 => ("week", "Неделя"),
        < 1440 => (primary ? "5h" : "other", $"{Math.Round(minutes.Value / 60.0):0} ч"),
        _ => (primary ? "other" : "week", $"{Math.Round(minutes.Value / 1440.0):0} дн"),
    };

    private static double Clamp(double v) => Math.Clamp(v, 0, 100);

    private static string? Text(JsonNode? n)
    {
        string? s = n is JsonValue ? n.ToString() : null;
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static double? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double p)) return p;
        return null;
    }

    /// <summary>Время: строка ISO 8601 или число секунд Unix (миллисекунды тоже понимает).</summary>
    public static DateTimeOffset? Time(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out string? s))
        {
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset t)) return t;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double num)) return null;
            return FromUnix(num);
        }
        double? d = Number(n);
        return d == null ? null : FromUnix(d.Value);
    }

    private static DateTimeOffset? FromUnix(double v)
    {
        if (v <= 0) return null;
        if (v > 100_000_000_000) v /= 1000; // миллисекунды
        return DateTimeOffset.FromUnixTimeMilliseconds((long)(v * 1000));
    }
}
