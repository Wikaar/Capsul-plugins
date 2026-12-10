using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace SteamWishlistPlugin;

/// <summary>Настройки плагина (plugins-data\steam-wishlist\settings.json).</summary>
public sealed class WishlistSettings
{
    /// <summary>Как ввели профиль: ссылка, имя или SteamID64.</summary>
    public string Profile { get; set; } = "";

    /// <summary>SteamID64, в который профиль превратился при сохранении.</summary>
    public string SteamId { get; set; } = "";

    /// <summary>Страна магазина — от неё цены и валюта.</summary>
    public string Country { get; set; } = "RU";

    public bool Alerts { get; set; } = true;
    public AlertMode Mode { get; set; } = AlertMode.Smart;

    /// <summary>Порог скидки для режима Threshold, %.</summary>
    public int MinDiscount { get; set; } = 50;

    /// <summary>Как часто проверять цены, часов.</summary>
    public int EveryHours { get; set; } = 3;

    public bool HasProfile => SteamId.Length > 0;

    public static WishlistSettings Load(string folder)
    {
        try
        {
            string path = Path.Combine(folder, "settings.json");
            if (File.Exists(path)) return JsonSerializer.Deserialize<WishlistSettings>(File.ReadAllText(path)) ?? new WishlistSettings();
        }
        catch
        {
            // испорчен — по умолчанию
        }
        return new WishlistSettings();
    }

    public void Save(string folder) =>
        File.WriteAllText(Path.Combine(folder, "settings.json"), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}

/// <summary>Понятная пользователю ошибка Steam («список закрыт», «профиля нет»).</summary>
public sealed class SteamException : Exception
{
    public SteamException(string message) : base(message) { }
}

/// <summary>
/// Открытые методы Steam, без ключа API: список желаемого (IWishlistService/GetWishlist — только у открытого профиля),
/// цены (IStoreBrowseService/GetItems — по стране) и SteamID64 по имени профиля (страница профиля ?xml=1).
/// </summary>
public static class SteamClient
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("CapsulDock-SteamWishlist/1.0");
        return h;
    }

    /// <summary>Профиль из настроек → SteamID64.</summary>
    public static async Task<string> ResolveAsync(string profile)
    {
        (string? id, string? vanity) = SteamParsers.ParseProfile(profile);
        if (id != null) return id;
        string xml = await GetAsync($"https://steamcommunity.com/id/{Uri.EscapeDataString(vanity!)}/?xml=1");
        try
        {
            return SteamParsers.ParseProfileXml(xml);
        }
        catch (FormatException ex)
        {
            throw new SteamException(ex.Message);
        }
    }

    public static async Task<List<WishlistEntry>> WishlistAsync(string steamId)
    {
        string json = await GetAsync($"https://api.steampowered.com/IWishlistService/GetWishlist/v1/?steamid={Uri.EscapeDataString(steamId)}");
        return SteamParsers.ParseWishlist(json);
    }

    /// <summary>Цены пачками по 50 игр.</summary>
    public static async Task<List<GamePrice>> PricesAsync(IReadOnlyList<uint> appIds, string country)
    {
        var all = new List<GamePrice>();
        foreach (uint[] chunk in appIds.Chunk(50))
        {
            var input = new
            {
                ids = chunk.Select(id => new { appid = id }).ToArray(),
                context = new { language = "russian", country_code = country.ToUpperInvariant() },
                data_request = new { include_basic_info = false },
            };
            string url = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(JsonSerializer.Serialize(input));
            all.AddRange(SteamParsers.ParseItems(await GetAsync(url)));
        }
        return all;
    }

    private static async Task<string> GetAsync(string url)
    {
        using HttpResponseMessage r = await Http.GetAsync(url);
        string body = await r.Content.ReadAsStringAsync();
        if (r.StatusCode == HttpStatusCode.TooManyRequests) throw new SteamException("Steam просит подождать — слишком много запросов");
        if (!r.IsSuccessStatusCode) throw new SteamException($"Steam ответил {(int)r.StatusCode}");
        return body;
    }
}
