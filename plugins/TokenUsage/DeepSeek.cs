using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace TokenUsagePlugin;

/// <summary>Настройки плагина (plugins-data\token-usage\settings.json). Ключ DeepSeek — зашифрованным DPAPI для вашей учётной записи Windows.</summary>
public sealed class UsageSettings
{
    public string DeepSeekKeyProtected { get; set; } = "";

    [JsonIgnore]
    public string DeepSeekKey
    {
        get
        {
            if (DeepSeekKeyProtected.Length == 0) return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(DeepSeekKeyProtected), null, DataProtectionScope.CurrentUser));
            }
            catch
            {
                return "";
            }
        }
        set => DeepSeekKeyProtected = value.Length == 0 ? "" :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    [JsonIgnore]
    public bool HasDeepSeek => DeepSeekKeyProtected.Length > 0;

    public static UsageSettings Load(string folder)
    {
        try
        {
            string path = Path.Combine(folder, "settings.json");
            if (File.Exists(path)) return JsonSerializer.Deserialize<UsageSettings>(File.ReadAllText(path)) ?? new UsageSettings();
        }
        catch
        {
            // испорчен — начинаем заново
        }
        return new UsageSettings();
    }

    public void Save(string folder) =>
        File.WriteAllText(Path.Combine(folder, "settings.json"), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

/// <summary>Баланс DeepSeek: GET api.deepseek.com/user/balance с ключом API.</summary>
public static class DeepSeekClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public static async Task<BalanceSnapshot> BalanceAsync(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/user/balance");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using HttpResponseMessage response = await Http.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("ключ DeepSeek не подходит");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"DeepSeek ответил {(int)response.StatusCode}");
        return BalanceSnapshot.Parse(body, DateTimeOffset.Now);
    }
}
