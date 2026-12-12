using System;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AiLimitsPlugin;

/// <summary>Вход Claude Code из .credentials.json (раздел claudeAiOauth).</summary>
internal sealed record ClaudeCredentials(string AccessToken, string? RefreshToken, DateTimeOffset? ExpiresAt, string? Plan);

/// <summary>Новый вход, который выдал сервер входа Claude в обмен на refresh-токен.</summary>
internal sealed record ClaudeRefreshResult(string AccessToken, string? RefreshToken, long? ExpiresInSeconds);

/// <summary>
/// Чистая логика обновления входа Claude Code (без файлов и сети — её проверяют тесты).
/// Пропуск доступа (accessToken) живёт несколько часов; Claude Code сам меняет его на новый по refreshToken,
/// но только пока запущен. После выключенного ПК пропуск истёк — плагин обновляет его так же, как Claude Code,
/// и записывает обратно в тот же файл, сохраняя всё остальное: refresh-токен при обмене меняется,
/// и Claude Code должен получить новый, иначе его вход пропадёт.
/// </summary>
internal static class ClaudeAuth
{
    /// <summary>Сервер входа и публичный идентификатор приложения Claude Code (те же, что у самого Claude Code).</summary>
    public const string TokenUrl = "https://platform.claude.com/v1/oauth/token";
    public const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";

    /// <summary>
    /// Обновлять заранее, если пропуску осталось меньше этого. Нарочно меньше, чем запас самого Claude Code:
    /// пока он запущен, он обновит вход раньше нас, и плагин просто прочитает новый вход из файла.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions Write = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Разобрать .credentials.json; null — входа через аккаунт Claude в файле нет.</summary>
    public static ClaudeCredentials? Parse(string json)
    {
        JsonNode? o = JsonNode.Parse(json)?["claudeAiOauth"];
        string? access = Str(o?["accessToken"]);
        if (string.IsNullOrWhiteSpace(access)) return null;
        string? refresh = Str(o?["refreshToken"]);
        DateTimeOffset? expires = Long(o?["expiresAt"]) is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return new ClaudeCredentials(access, string.IsNullOrWhiteSpace(refresh) ? null : refresh, expires, Str(o?["subscriptionType"]));
    }

    /// <summary>Пропуск истёк или вот-вот истечёт (срок неизвестен — считаем живым, проверит сервер).</summary>
    public static bool Expired(ClaudeCredentials c, DateTimeOffset now) => c.ExpiresAt is DateTimeOffset e && e - now < Margin;

    /// <summary>Тело запроса на обмен refresh-токена (JSON, как у Claude Code).</summary>
    public static string RefreshBody(string refreshToken) => new JsonObject
    {
        ["grant_type"] = "refresh_token",
        ["refresh_token"] = refreshToken,
        ["client_id"] = ClientId,
    }.ToJsonString();

    /// <summary>Ответ сервера входа: access_token, refresh_token (новый, если выдан), expires_in в секундах.</summary>
    public static ClaudeRefreshResult ParseRefresh(string body)
    {
        JsonNode? o = JsonNode.Parse(body);
        string? access = Str(o?["access_token"]);
        if (string.IsNullOrWhiteSpace(access)) throw new FormatException("в ответе нет access_token");
        string? refresh = Str(o?["refresh_token"]);
        return new ClaudeRefreshResult(access, string.IsNullOrWhiteSpace(refresh) ? null : refresh, Long(o?["expires_in"]));
    }

    /// <summary>
    /// Вписать новый вход в текст .credentials.json, не трогая остальные поля (тариф, scopes, входы MCP и т. п.).
    /// null — пока мы обменивали токен, файл уже обновил кто-то другой (Claude Code): его вход новее, наш не пишем.
    /// </summary>
    public static string? Merge(string fileJson, string usedRefreshToken, ClaudeRefreshResult fresh, DateTimeOffset now)
    {
        if (JsonNode.Parse(fileJson) is not JsonObject root || root["claudeAiOauth"] is not JsonObject o) return null;
        if (Str(o["refreshToken"]) != usedRefreshToken) return null;
        o["accessToken"] = fresh.AccessToken;
        o["refreshToken"] = fresh.RefreshToken ?? usedRefreshToken;
        if (fresh.ExpiresInSeconds is long s) o["expiresAt"] = now.AddSeconds(s).ToUnixTimeMilliseconds();
        return root.ToJsonString(Write);
    }

    /// <summary>Вход из обновлённого файла (для ответа читателю лимитов).</summary>
    public static ClaudeCredentials Apply(ClaudeCredentials old, ClaudeRefreshResult fresh, DateTimeOffset now) =>
        new(fresh.AccessToken, fresh.RefreshToken ?? old.RefreshToken,
            fresh.ExpiresInSeconds is long s ? now.AddSeconds(s) : null, old.Plan);

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out double d)) return (long)d;
        if (v.TryGetValue(out string? s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long p)) return p;
        return null;
    }
}
