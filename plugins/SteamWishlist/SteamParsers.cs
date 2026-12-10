using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SteamWishlistPlugin;

/// <summary>Игра из списка желаемого: appid, место в списке (priority, 0 — без места) и когда добавлена.</summary>
public sealed record WishlistEntry(uint AppId, int Priority, DateTimeOffset? Added);

/// <summary>
/// Цена игры в магазине Steam для выбранного региона. Цены — в сотых долях валюты, как их отдаёт Steam
/// (35990 = 359,90 ₽); Formatted — строкой, как в магазине («3599 руб»).
/// </summary>
public sealed record GamePrice
{
    public uint AppId { get; init; }
    public string Name { get; init; } = "";
    public long? FinalCents { get; init; }
    public long? OriginalCents { get; init; }
    public int DiscountPct { get; init; }
    public string Formatted { get; init; } = "";
    public string FormattedOriginal { get; init; } = "";
    public DateTimeOffset? DiscountEnds { get; init; }
    public bool Free { get; init; }

    /// <summary>В этом регионе игру не продают (Steam так помечает, например, игры CD Projekt в России).</summary>
    public bool Unavailable { get; init; }

    public bool OnSale => DiscountPct > 0 && FinalCents != null;
    public bool HasPrice => FinalCents != null && !Free && !Unavailable;
}

/// <summary>Разбор ответов Steam и того, что пользователь вставил как профиль. Без WPF и сети — проверяется тестами.</summary>
public static class SteamParsers
{
    /// <summary>
    /// Что ввели в настройках: SteamID64 («76561198…»), ссылку /profiles/&lt;id&gt; или /id/&lt;имя&gt;, или просто имя профиля.
    /// Возвращает либо SteamID64, либо короткое имя (его потом переводит в SteamID страница профиля).
    /// </summary>
    public static (string? steamId, string? vanity) ParseProfile(string input)
    {
        string s = (input ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) throw new FormatException("Вставьте ссылку на профиль Steam или SteamID64.");
        Match m = Regex.Match(s, @"steamcommunity\.com/profiles/(\d{17})", RegexOptions.IgnoreCase);
        if (m.Success) return (m.Groups[1].Value, null);
        m = Regex.Match(s, @"steamcommunity\.com/id/([A-Za-z0-9_\-]{2,32})", RegexOptions.IgnoreCase);
        if (m.Success) return (null, m.Groups[1].Value);
        if (Regex.IsMatch(s, @"^7656119\d{10}$")) return (s, null);
        if (Regex.IsMatch(s, @"^[A-Za-z0-9_\-]{2,32}$") && !Regex.IsMatch(s, @"^\d+$")) return (null, s);
        throw new FormatException("Не понял профиль: нужна ссылка вида steamcommunity.com/id/имя или /profiles/7656119…, либо SteamID64.");
    }

    /// <summary>Страница профиля ?xml=1: &lt;steamID64&gt;7656119…&lt;/steamID64&gt;, или &lt;error&gt;, если профиля нет.</summary>
    public static string ParseProfileXml(string xml)
    {
        Match m = Regex.Match(xml ?? "", @"<steamID64>\s*(\d{17})\s*</steamID64>");
        if (m.Success) return m.Groups[1].Value;
        throw new FormatException("Такого профиля Steam нет.");
    }

    /// <summary>IWishlistService/GetWishlist: {"response":{"items":[{"appid":…,"priority":…,"date_added":…}]}}. Пусто — список пуст или закрыт.</summary>
    public static List<WishlistEntry> ParseWishlist(string json)
    {
        JsonNode? root = JsonNode.Parse(json);
        JsonArray? items = root?["response"]?["items"] as JsonArray;
        var list = new List<WishlistEntry>();
        if (items == null) return list;
        foreach (JsonNode? i in items)
        {
            uint id = (uint)(Long(i?["appid"]) ?? 0);
            if (id == 0) continue;
            long? added = Long(i?["date_added"]);
            list.Add(new WishlistEntry(id, (int)(Long(i?["priority"]) ?? 0), added is > 0 ? DateTimeOffset.FromUnixTimeSeconds(added.Value) : null));
        }
        return list;
    }

    /// <summary>IStoreBrowseService/GetItems: store_items[] с best_purchase_option (цена, скидка, конец скидки).</summary>
    public static List<GamePrice> ParseItems(string json)
    {
        JsonNode? root = JsonNode.Parse(json);
        JsonArray? items = root?["response"]?["store_items"] as JsonArray;
        var list = new List<GamePrice>();
        if (items == null) return list;
        foreach (JsonNode? i in items)
        {
            uint id = (uint)(Long(i?["appid"]) ?? Long(i?["id"]) ?? 0);
            if (id == 0) continue;
            bool unavailable = Bool(i?["unvailable_for_country_restriction"]) || Bool(i?["unavailable_for_country_restriction"]);
            JsonNode? best = i?["best_purchase_option"];
            DateTimeOffset? ends = null;
            if (best?["active_discounts"] is JsonArray discounts)
            {
                long? end = discounts.Select(d => Long(d?["discount_end_date"])).Where(e => e > 0).Min();
                if (end != null) ends = DateTimeOffset.FromUnixTimeSeconds(end.Value);
            }
            list.Add(new GamePrice
            {
                AppId = id,
                Name = (string?)i?["name"] ?? "",
                FinalCents = Long(best?["final_price_in_cents"]),
                OriginalCents = Long(best?["original_price_in_cents"]),
                DiscountPct = (int)(Long(best?["discount_pct"]) ?? 0),
                Formatted = (string?)best?["formatted_final_price"] ?? "",
                FormattedOriginal = (string?)best?["formatted_original_price"] ?? "",
                DiscountEnds = ends,
                Free = Bool(i?["is_free"]),
                Unavailable = unavailable,
            });
        }
        return list;
    }

    /// <summary>Валюта магазина по стране — для голоса («275 рублей»); null — говорим, как пишет магазин.</summary>
    public static string? CurrencyOf(string country) => (country ?? "").ToUpperInvariant() switch
    {
        "RU" => "RUB",
        "US" => "USD",
        "KZ" => "KZT",
        "UA" => "UAH",
        _ => null,
    };

    /// <summary>Steam отдаёт числа то числом, то строкой («35990»).</summary>
    private static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out long l)) return l;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out string? s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long p)) return p;
        return null;
    }

    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) && b;
}
