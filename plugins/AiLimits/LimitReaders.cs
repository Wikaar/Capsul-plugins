using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AiLimitsPlugin;

/// <summary>Понятная причина, почему лимиты не прочитались (её показывает виджет и говорит помощник).</summary>
public sealed class LimitsException : Exception
{
    public LimitsException(string message) : base(message) { }
}

/// <summary>
/// Где что лежит на этом компьютере. Вход Codex плагин только читает; вход Claude Code, если он истёк, обновляет
/// сам (как это сделал бы Claude Code) и записывает обратно в .credentials.json — см. ClaudeAuth.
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
/// Берём вход Claude Code из .credentials.json и спрашиваем api.anthropic.com/api/oauth/usage.
/// Пропуск входа истёк (например, ПК был выключен и Claude Code его не обновлял) — обновляем его сами
/// по refresh-токену и записываем обратно в тот же файл (см. ClaudeAuth).
/// Официально это не описано, поэтому ответ разбирается осторожно.
/// </summary>
internal sealed class ClaudeLimitsReader
{
    /// <summary>Одно обновление входа за раз на весь процесс.</summary>
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    /// <summary>Обмен этого refresh-токена не удался — не повторять его до указанного времени.</summary>
    private static string? _failedToken;
    private static DateTimeOffset _failedUntil;
    private static string? _failedMessage;

    private readonly HttpClient _http;

    public ClaudeLimitsReader(HttpClient http) => _http = http;

    public async Task<ServiceLimits> ReadAsync()
    {
        (string file, ClaudeCredentials c) = Load();
        bool refreshed = false;
        if (ClaudeAuth.Expired(c, DateTimeOffset.Now) && c.RefreshToken != null)
        {
            c = await RefreshAsync(file, c);
            refreshed = true;
        }

        using HttpResponseMessage response = await UsageAsync(c.AccessToken);
        HttpResponseMessage last = response;
        HttpResponseMessage? retry = null;
        try
        {
            if (Unauthorized(response) && !refreshed && c.RefreshToken != null)
            {
                // срок в файле ещё не вышел, а сервер пропуск не принял — обновляем вход и пробуем ещё раз
                c = await RefreshAsync(file, c, force: true);
                retry = await UsageAsync(c.AccessToken);
                last = retry;
            }
            string body = await last.Content.ReadAsStringAsync();
            if (Unauthorized(last))
                throw new LimitsException(c.RefreshToken == null
                    ? "вход Claude Code устарел — запустите Claude Code, он обновит вход сам"
                    : "Claude не принял вход Claude Code — войдите в Claude Code заново (/login)");
            if ((int)last.StatusCode == 429) throw new LimitsException("Claude просит спрашивать реже — повторю позже");
            if (!last.IsSuccessStatusCode) throw new LimitsException($"Claude ответил {(int)last.StatusCode}");
            ServiceLimits l = LimitParsers.ParseClaude(body, DateTimeOffset.Now);
            return new ServiceLimits { Service = l.Service, Windows = l.Windows, Plan = c.Plan, Source = l.Source, At = l.At };
        }
        finally
        {
            retry?.Dispose();
        }
    }

    private static bool Unauthorized(HttpResponseMessage r) => r.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private Task<HttpResponseMessage> UsageAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        request.Headers.TryAddWithoutValidation("User-Agent", "CapsulDock-AiLimits/1.0");
        return SendAndDisposeAsync(request);
    }

    private async Task<HttpResponseMessage> SendAndDisposeAsync(HttpRequestMessage request)
    {
        using (request) return await _http.SendAsync(request);
    }

    /// <summary>
    /// Обменять refresh-токен на новый вход и записать его в .credentials.json.
    /// Перед обменом и перед записью файл перечитывается: если Claude Code уже обновил вход сам, берём его вход
    /// и свой не пишем — так два обновления не затирают друг друга.
    /// </summary>
    private async Task<ClaudeCredentials> RefreshAsync(string file, ClaudeCredentials c, bool force = false)
    {
        await RefreshGate.WaitAsync();
        try
        {
            // Claude Code (или прошлое обновление) мог уже сменить вход в файле
            if (TryRead(file) is ClaudeCredentials disk && disk.AccessToken != c.AccessToken)
            {
                if (!ClaudeAuth.Expired(disk, DateTimeOffset.Now)) return disk;
                c = disk;
            }
            else if (!force && !ClaudeAuth.Expired(c, DateTimeOffset.Now))
            {
                return c;
            }
            string refreshToken = c.RefreshToken ?? throw new LimitsException("вход Claude Code устарел — запустите Claude Code, он обновит вход сам");
            if (refreshToken == _failedToken && DateTimeOffset.Now < _failedUntil)
                throw new LimitsException(_failedMessage ?? "не удалось обновить вход Claude Code");

            using var request = new HttpRequestMessage(HttpMethod.Post, ClaudeAuth.TokenUrl)
            {
                Content = new StringContent(ClaudeAuth.RefreshBody(refreshToken), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
            request.Headers.TryAddWithoutValidation("User-Agent", "CapsulDock-AiLimits/1.0");
            using HttpResponseMessage response = await _http.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                // 400/401 — refresh-токен больше не действует (вышли из аккаунта, вход сброшен): нужен новый вход
                bool dead = (int)response.StatusCode is 400 or 401 or 403;
                string message = dead
                    ? "вход Claude Code сброшен — войдите в Claude Code заново (/login)"
                    : $"не удалось обновить вход Claude Code (ответ {(int)response.StatusCode}) — повторю позже";
                _failedToken = refreshToken;
                _failedUntil = DateTimeOffset.Now + (dead ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(5));
                _failedMessage = message;
                // вдруг Claude Code как раз обновил вход сам — тогда берём его
                if (TryRead(file) is ClaudeCredentials now && now.RefreshToken != refreshToken && !ClaudeAuth.Expired(now, DateTimeOffset.Now))
                    return now;
                throw new LimitsException(message);
            }

            ClaudeRefreshResult fresh = ClaudeAuth.ParseRefresh(body);
            DateTimeOffset at = DateTimeOffset.Now;
            string? merged = ClaudeAuth.Merge(ReadShared(file), refreshToken, fresh, at);
            if (merged == null)
            {
                // файл за это время обновил Claude Code — его вход главнее
                if (TryRead(file) is ClaudeCredentials other) return other;
            }
            else
            {
                WriteAtomic(file, merged);
            }
            return ClaudeAuth.Apply(c, fresh, at);
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    /// <summary>
    /// Записать файл целиком или никак: сначала во временный рядом, потом подменить (права и владелец файла сохраняются).
    /// </summary>
    private static void WriteAtomic(string file, string text)
    {
        string temp = file + ".capsul-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            try
            {
                File.Replace(temp, file, null, ignoreMetadataErrors: true);
            }
            catch (PlatformNotSupportedException)
            {
                File.Move(temp, file, overwrite: true);
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* не страшно */ }
        }
    }

    /// <summary>Вход из .credentials.json (Claude Code на Windows хранит вход там) и путь к этому файлу.</summary>
    private static (string file, ClaudeCredentials c) Load()
    {
        foreach (string dir in Paths.ClaudeDirs())
        {
            string file = Path.Combine(dir, ".credentials.json");
            if (TryRead(file) is ClaudeCredentials c) return (file, c);
        }
        throw new LimitsException("не нашёл вход Claude Code — войдите в Claude Code на этом компьютере");
    }

    private static ClaudeCredentials? TryRead(string file)
    {
        if (!File.Exists(file)) return null;
        try
        {
            return ClaudeAuth.Parse(ReadShared(file));
        }
        catch
        {
            return null; // файл пишется прямо сейчас или испорчен
        }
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
