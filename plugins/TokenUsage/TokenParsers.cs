using System;
using System.Globalization;
using System.Text.Json.Nodes;

namespace TokenUsagePlugin;

/// <summary>Токены одного ответа или суммы за период.</summary>
public struct TokenCounts
{
    /// <summary>Вход без кэша.</summary>
    public long Input;
    public long Output;
    /// <summary>Вход, прочитанный из кэша.</summary>
    public long CacheRead;
    /// <summary>Вход, записанный в кэш (только у Claude).</summary>
    public long CacheWrite;
    /// <summary>Сколько из выхода — «размышления» (только у Codex, уже входят в Output).</summary>
    public long Reasoning;
    public int Calls;

    public readonly long Cache => CacheRead + CacheWrite;
    public readonly long Total => Input + Output + CacheRead + CacheWrite;
    public readonly bool IsEmpty => Total == 0;

    public void Add(TokenCounts o)
    {
        Input += o.Input;
        Output += o.Output;
        CacheRead += o.CacheRead;
        CacheWrite += o.CacheWrite;
        Reasoning += o.Reasoning;
        Calls += o.Calls;
    }
}

/// <summary>Один ответ модели: когда, какая модель, сколько токенов.</summary>
public readonly record struct UsageRecord(DateTimeOffset At, string Model, TokenCounts Tokens);

/// <summary>
/// Журнал Claude Code (projects\&lt;проект&gt;\*.jsonl): строки type = assistant с message.usage —
/// input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens. Один ответ может
/// попасть в журнал несколько раз (и в разные файлы при продолжении сессии), поэтому есть ключ
/// message.id + requestId для повторов.
/// </summary>
public static class ClaudeLogParser
{
    public static (string? key, UsageRecord record)? ParseLine(string line)
    {
        if (!line.Contains("\"usage\"", StringComparison.Ordinal)) return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch
        {
            return null;
        }
        if (root is not JsonObject o || o["type"]?.ToString() != "assistant") return null;
        JsonNode? message = o["message"];
        if (message?["usage"] is not JsonObject u) return null;
        if (Json.Time(o["timestamp"]) is not DateTimeOffset at) return null;
        var t = new TokenCounts
        {
            Input = Json.Long(u["input_tokens"]),
            Output = Json.Long(u["output_tokens"]),
            CacheRead = Json.Long(u["cache_read_input_tokens"]),
            CacheWrite = Json.Long(u["cache_creation_input_tokens"]),
            Calls = 1,
        };
        if (t.IsEmpty) return null;
        string model = message["model"]?.ToString() ?? "";
        if (model == "<synthetic>") return null; // служебные ответы самого Claude Code, не модель
        string? id = message["id"]?.ToString();
        string? request = o["requestId"]?.ToString();
        string? key = id != null || request != null ? id + ":" + request : null;
        return (key, new UsageRecord(at, model, t));
    }
}

/// <summary>Что помним о файле журнала Codex, читая его по кускам: модель и последний накопленный итог.</summary>
public sealed class CodexFileState
{
    public string Model { get; set; } = "";
    public TokenCounts? LastTotal { get; set; }
}

/// <summary>
/// Журнал Codex (sessions\ГГГГ\ММ\ДД\rollout-*.jsonl): модель — в строках turn_context (payload.model),
/// токены — в событиях token_count: info.total_token_usage (накопленный итог сессии) и info.last_token_usage
/// (последний ответ). Считаем разницу итогов — так повторные события не задваивают счёт.
/// У OpenAI input_tokens уже включает cached_input_tokens, а output_tokens — reasoning_output_tokens.
/// </summary>
public static class CodexLogParser
{
    public static UsageRecord? ParseLine(string line, CodexFileState state)
    {
        bool context = line.Contains("\"turn_context\"", StringComparison.Ordinal);
        if (!context && !line.Contains("\"token_count\"", StringComparison.Ordinal)) return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(line);
        }
        catch
        {
            return null;
        }
        if (root is not JsonObject o) return null;
        JsonNode? payload = o["payload"];
        if (o["type"]?.ToString() == "turn_context")
        {
            string? model = payload?["model"]?.ToString();
            if (!string.IsNullOrWhiteSpace(model)) state.Model = model;
            return null;
        }
        if (payload?["type"]?.ToString() != "token_count" || payload["info"] is not JsonObject info) return null;
        if (Json.Time(o["timestamp"]) is not DateTimeOffset at) return null;

        TokenCounts delta;
        if (info["total_token_usage"] is JsonObject total)
        {
            TokenCounts now = Counts(total);
            if (state.LastTotal is TokenCounts prev && now.Total >= prev.Total)
            {
                delta = Minus(now, prev);
            }
            else if (state.LastTotal != null && info["last_token_usage"] is JsonObject last)
            {
                delta = Counts(last); // итог уменьшился — сессию сжали или начали заново
            }
            else
            {
                // первое событие файла: продолженная сессия несёт в итоге и старые токены — берём только этот ответ
                delta = info["last_token_usage"] is JsonObject first ? Counts(first) : now;
            }
            state.LastTotal = now;
        }
        else if (info["last_token_usage"] is JsonObject last)
        {
            delta = Counts(last);
        }
        else
        {
            return null;
        }
        if (delta.IsEmpty) return null; // повтор того же события
        delta.Calls = 1;
        return new UsageRecord(at, state.Model, delta);
    }

    private static TokenCounts Counts(JsonObject u)
    {
        long input = Json.Long(u["input_tokens"]);
        long cached = Math.Min(Json.Long(u["cached_input_tokens"]), input);
        return new TokenCounts
        {
            Input = input - cached,
            CacheRead = cached,
            Output = Json.Long(u["output_tokens"]),
            Reasoning = Json.Long(u["reasoning_output_tokens"]),
        };
    }

    private static TokenCounts Minus(TokenCounts a, TokenCounts b) => new()
    {
        Input = Math.Max(0, a.Input - b.Input),
        Output = Math.Max(0, a.Output - b.Output),
        CacheRead = Math.Max(0, a.CacheRead - b.CacheRead),
        CacheWrite = Math.Max(0, a.CacheWrite - b.CacheWrite),
        Reasoning = Math.Max(0, a.Reasoning - b.Reasoning),
    };
}

internal static class Json
{
    public static long Long(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue(out long l)) return Math.Max(0, l);
        if (v.TryGetValue(out double d)) return Math.Max(0, (long)d);
        return 0;
    }

    public static DateTimeOffset? Time(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue(out string? s)
                         && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset t)
            ? t
            : null;
}
