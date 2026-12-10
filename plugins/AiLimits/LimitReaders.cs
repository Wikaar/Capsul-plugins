using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace AiLimitsPlugin;

/// <summary>Понятная причина, почему лимиты не прочитались (её показывает виджет и говорит помощник).</summary>
public sealed class LimitsException : Exception
{
    public LimitsException(string message) : base(message) { }
}

/// <summary>
/// Где что лежит на этом компьютере. Плагин только читает эти файлы: вход Claude Code и Codex не меняет и не обновляет.
/// </summary>
internal static class Paths
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Папки Claude Code: CLAUDE_CONFIG_DIR (можно несколько через запятую), ~\.claude, ~\.config\claude.</summary>
    public static IEnumerable<string> ClaudeDirs()
    {
        var list = new List<string>();
        string? env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(env)) list.AddRange(env.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        list.Add(Path.Combine(Home, ".claude"));
        list.Add(Path.Combine(Home, ".config", "claude"));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists);
    }

    /// <summary>Папки Codex: CODEX_HOME, ~\.codex и папка Codex Капсулки (мозг ChatGPT в Доке).</summary>
    public static IEnumerable<string> CodexHomes()
    {
        var list = new List<string>();
        string? env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env)) list.Add(env.Trim());
        list.Add(Path.Combine(Home, ".codex"));
        list.Add(DockCodexHome);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists);
    }

    public static string DockCodexHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CapsulDock", "Capsul", "codex-home");
}

/// <summary>
/// Лимиты подписки Claude (Pro/Max) — те же, что Claude Code показывает в /usage: окно 5 часов и неделя.
/// Берём токен входа Claude Code из .credentials.json и спрашиваем api.anthropic.com/api/oauth/usage.
/// Официально это не описано, поэтому ответ разбирается осторожно.
/// </summary>
internal sealed class ClaudeLimitsReader
{
    private readonly HttpClient _http;

    public ClaudeLimitsReader(HttpClient http) => _http = http;

    public async Task<ServiceLimits> ReadAsync()
    {
        (string token, string? plan) = Token();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        request.Headers.TryAddWithoutValidation("User-Agent", "CapsulDock-AiLimits/1.0");
        using HttpResponseMessage response = await _http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LimitsException("вход Claude Code устарел — запустите Claude Code, он обновит вход сам");
        if ((int)response.StatusCode == 429) throw new LimitsException("Claude просит спрашивать реже — повторю позже");
        if (!response.IsSuccessStatusCode) throw new LimitsException($"Claude ответил {(int)response.StatusCode}");
        ServiceLimits l = LimitParsers.ParseClaude(body, DateTimeOffset.Now);
        return new ServiceLimits { Service = l.Service, Windows = l.Windows, Plan = plan, Source = l.Source, At = l.At };
    }

    /// <summary>Токен из .credentials.json (Claude Code на Windows хранит вход там).</summary>
    private static (string token, string? plan) Token()
    {
        foreach (string dir in Paths.ClaudeDirs())
        {
            string file = Path.Combine(dir, ".credentials.json");
            if (!File.Exists(file)) continue;
            try
            {
                JsonNode? o = JsonNode.Parse(ReadShared(file))?["claudeAiOauth"];
                string? token = o?["accessToken"]?.ToString();
                if (!string.IsNullOrWhiteSpace(token)) return (token, o?["subscriptionType"]?.ToString());
            }
            catch
            {
                // файл пишется прямо сейчас или испорчен — пробуем следующий
            }
        }
        throw new LimitsException("не нашёл вход Claude Code — войдите в Claude Code на этом компьютере");
    }

    internal static string ReadShared(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }
}

/// <summary>
/// Лимиты подписки ChatGPT для Codex (окно 5 часов и неделя). Сначала — онлайн, как их видит сам Codex
/// (chatgpt.com/backend-api/wham/usage с его входом из auth.json); не вышло — последняя запись token_count
/// из журналов Codex (они обновляются после каждого ответа). Мозг ChatGPT в Доке работает через Codex,
/// поэтому его ответы тоже тратят эти лимиты.
/// Лимиты обычного чата ChatGPT OpenAI нигде не публикует — их здесь нет.
/// </summary>
internal sealed class CodexLimitsReader
{
    private readonly HttpClient _http;

    public CodexLimitsReader(HttpClient http) => _http = http;

    public async Task<ServiceLimits> ReadAsync()
    {
        string? onlineError = null;
        foreach (string home in Paths.CodexHomes())
        {
            (string token, string? account)? auth = Auth(home);
            if (auth == null) continue;
            try
            {
                return await OnlineAsync(auth.Value.token, auth.Value.account);
            }
            catch (Exception ex)
            {
                onlineError ??= ex is LimitsException ? ex.Message : "ChatGPT не ответил";
            }
        }
        ServiceLimits? fromLog = FromLogs();
        if (fromLog != null) return fromLog;
        throw new LimitsException(onlineError ?? "не нашёл вход Codex — войдите в Codex или в ChatGPT в настройках Капсулки");
    }

    private async Task<ServiceLimits> OnlineAsync(string token, string? account)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (!string.IsNullOrWhiteSpace(account)) request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", account);
        request.Headers.TryAddWithoutValidation("User-Agent", "codex-cli");
        request.Headers.TryAddWithoutValidation("OAI-Product-Sku", "codex");
        using HttpResponseMessage response = await _http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LimitsException("вход Codex устарел — откройте Codex или Капсулку с ChatGPT, вход обновится");
        if (!response.IsSuccessStatusCode) throw new LimitsException($"ChatGPT ответил {(int)response.StatusCode}");
        return LimitParsers.ParseCodexUsage(body, DateTimeOffset.Now);
    }

    /// <summary>auth.json: tokens.access_token и tokens.account_id (вход через аккаунт ChatGPT, не ключ API).</summary>
    private static (string token, string? account)? Auth(string home)
    {
        string file = Path.Combine(home, "auth.json");
        if (!File.Exists(file)) return null;
        try
        {
            JsonNode? tokens = JsonNode.Parse(ClaudeLimitsReader.ReadShared(file))?["tokens"];
            string? token = tokens?["access_token"]?.ToString();
            return string.IsNullOrWhiteSpace(token) ? null : (token, tokens?["account_id"]?.ToString());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Свежайшая запись о лимитах в журналах всех папок Codex (смотрим только конец нескольких последних файлов).</summary>
    private static ServiceLimits? FromLogs()
    {
        ServiceLimits? best = null;
        foreach (string home in Paths.CodexHomes())
        {
            string sessions = Path.Combine(home, "sessions");
            if (!Directory.Exists(sessions)) continue;
            IEnumerable<FileInfo> files;
            try
            {
                files = new DirectoryInfo(sessions).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(5).ToList();
            }
            catch
            {
                continue;
            }
            foreach (FileInfo f in files)
            {
                ServiceLimits? l = LastInFile(f.FullName);
                if (l != null && (best == null || l.At > best.At)) best = l;
            }
        }
        return best;
    }

    private static ServiceLimits? LastInFile(string file)
    {
        try
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int tail = 512 * 1024; // записи о лимитах идут после каждого ответа — хватает конца файла
            if (s.Length > tail) s.Seek(-tail, SeekOrigin.End);
            using var r = new StreamReader(s, Encoding.UTF8);
            string[] lines = r.ReadToEnd().Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
                if (LimitParsers.ParseCodexLogLine(lines[i]) is ServiceLimits l) return l;
        }
        catch
        {
            // файл занят или испорчен
        }
        return null;
    }
}
