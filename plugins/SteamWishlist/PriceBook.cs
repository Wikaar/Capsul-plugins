using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using CapsulPlugins;

namespace SteamWishlistPlugin;

/// <summary>Когда присылать карточку о цене.</summary>
public enum AlertMode
{
    /// <summary>Началась скидка (или стала больше) либо цена ниже самой низкой, что плагин видел.</summary>
    Smart,

    /// <summary>Любое снижение цены, даже на пару рублей.</summary>
    AnyDrop,

    /// <summary>Только скидка не меньше порога.</summary>
    Threshold,
}

/// <summary>Что плагин помнит об игре между проверками.</summary>
public sealed class PriceRecord
{
    public long? LastCents { get; set; }
    public long? LowestCents { get; set; }
    public string LowestFormatted { get; set; } = "";
    public DateTimeOffset? LowestAt { get; set; }

    /// <summary>О какой скидке уже сказали («50|1797271200»): та же скидка второй карточки не даёт.</summary>
    public string AlertedSale { get; set; } = "";
}

/// <summary>Повод для карточки: игра подешевела.</summary>
public sealed record PriceAlert(GamePrice Game, bool NewLow, long? WasCents);

/// <summary>
/// Память цен (plugins-data\steam-wishlist\prices.json): последняя и самая низкая цена каждой игры и о каких скидках
/// уже сказали. По ней решается, присылать ли карточку. Без WPF и сети — проверяется тестами.
/// </summary>
public sealed class PriceBook
{
    public Dictionary<uint, PriceRecord> Games { get; set; } = new();

    /// <summary>Для какого региона цены: регион сменили — старые цены не сравниваем.</summary>
    public string Country { get; set; } = "";

    /// <summary>
    /// Учесть новые цены и вернуть, о чём сказать. Игра, которую плагин видит впервые (в том числе при самой первой проверке),
    /// карточки не даёт, кроме случая, когда она уже со скидкой и это не первая проверка.
    /// </summary>
    public List<PriceAlert> Update(IReadOnlyList<GamePrice> prices, string country, AlertMode mode, int minDiscount, DateTimeOffset now)
    {
        bool firstRun = Games.Count == 0 || !string.Equals(Country, country, StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(Country, country, StringComparison.OrdinalIgnoreCase)) Games.Clear();
        Country = country;
        var alerts = new List<PriceAlert>();
        var seen = new HashSet<uint>();
        foreach (GamePrice g in prices)
        {
            seen.Add(g.AppId);
            if (!g.HasPrice) continue;
            long price = g.FinalCents!.Value;
            bool known = Games.TryGetValue(g.AppId, out PriceRecord? r);
            r ??= new PriceRecord();
            long? was = r.LastCents;
            bool newLow = known && r.LowestCents != null && price < r.LowestCents;
            string saleKey = g.OnSale ? $"{g.DiscountPct}|{g.DiscountEnds?.ToUnixTimeSeconds()}" : "";
            bool newSale = g.OnSale && saleKey != r.AlertedSale && (r.AlertedSale.Length == 0 || g.DiscountPct > SalePct(r.AlertedSale));

            bool alert = mode switch
            {
                AlertMode.AnyDrop => known ? was != null && price < was : !firstRun && g.OnSale,
                AlertMode.Threshold => newSale && g.DiscountPct >= minDiscount && !firstRun,
                _ => (newSale && !firstRun) || newLow,
            };
            if (alert) alerts.Add(new PriceAlert(g, newLow, was));

            if (g.OnSale) { if (newSale || alert) r.AlertedSale = saleKey; }
            else r.AlertedSale = "";
            r.LastCents = price;
            if (r.LowestCents == null || price < r.LowestCents)
            {
                r.LowestCents = price;
                r.LowestFormatted = g.Formatted;
                r.LowestAt = now;
            }
            Games[g.AppId] = r;
        }
        // убрали из списка желаемого — забываем
        foreach (uint id in Games.Keys.Where(id => !seen.Contains(id)).ToList()) Games.Remove(id);
        return alerts;
    }

    private static int SalePct(string key) =>
        int.TryParse(key.Split('|')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) ? p : 0;

    public bool IsLowest(GamePrice g) =>
        g.HasPrice && Games.TryGetValue(g.AppId, out PriceRecord? r) && r.LowestCents != null && g.FinalCents <= r.LowestCents;
}

/// <summary>Тексты для голоса, мозга и карточек.</summary>
public static class WishlistText
{
    /// <summary>Цена для голоса: «275 рублей» (если знаем валюту), иначе как в магазине.</summary>
    public static string SpokenPrice(GamePrice g, string country)
    {
        if (g.Free) return "бесплатно";
        if (g.FinalCents == null) return "нет цены";
        string? currency = SteamParsers.CurrencyOf(country);
        return currency != null ? Format.SpokenMoney(g.FinalCents.Value / 100m, currency) : g.Formatted;
    }

    /// <summary>«до 17 дек» для виджета и карточки.</summary>
    public static string Until(DateTimeOffset? at) =>
        at == null ? "" : "до " + at.Value.ToLocalTime().ToString("d MMM", CultureInfo.GetCultureInfo("ru-RU")).TrimEnd('.');

    /// <summary>Строка карточки: «Hollow Knight: −50%, 275 руб вместо 550 руб, до 17 дек. Ниже ещё не было.»</summary>
    public static string AlertLine(PriceAlert a)
    {
        GamePrice g = a.Game;
        var sb = new StringBuilder(g.Name).Append(": ");
        if (g.OnSale)
        {
            sb.Append($"−{g.DiscountPct}%, {g.Formatted}");
            if (g.FormattedOriginal.Length > 0) sb.Append(" вместо ").Append(g.FormattedOriginal);
            if (g.DiscountEnds != null) sb.Append(", ").Append(Until(g.DiscountEnds));
        }
        else sb.Append("подешевела до ").Append(g.Formatted);
        if (a.NewLow) sb.Append(". Самая низкая цена, что я видел");
        return sb.Append('.').ToString();
    }

    /// <summary>Несколько поводов сразу — одна карточка: первые три подробно, остальные числом.</summary>
    public static (string title, string text) AlertCard(IReadOnlyList<PriceAlert> alerts)
    {
        if (alerts.Count == 1) return ("Скидка в Steam", AlertLine(alerts[0]));
        var lines = alerts.Take(3).Select(AlertLine).ToList();
        if (alerts.Count > 3) lines.Add($"И ещё {alerts.Count - 3} {Format.Plural(alerts.Count - 3, "игра", "игры", "игр")}.");
        return ($"Скидки в Steam: {alerts.Count} {Format.Plural(alerts.Count, "игра", "игры", "игр")}", string.Join("\n", lines));
    }

    /// <summary>Голосом: «Из 25 игр со скидкой 3: Hollow Knight — минус 50%, 275 рублей; …».</summary>
    public static string SpokenSales(IReadOnlyList<GamePrice> games, string country)
    {
        if (games.Count == 0) return "Список желаемого пуст.";
        var sales = games.Where(g => g.OnSale).OrderByDescending(g => g.DiscountPct).ToList();
        if (sales.Count == 0)
            return $"Из {games.Count} {Format.Plural(games.Count, "игры", "игр", "игр")} в списке желаемого скидок сейчас нет.";
        string head = $"Из {games.Count} {Format.Plural(games.Count, "игры", "игр", "игр")} со скидкой {sales.Count}";
        var parts = sales.Take(5).Select(g => $"{g.Name} — минус {g.DiscountPct}%, {SpokenPrice(g, country)}").ToList();
        string more = sales.Count > 5 ? $" и ещё {sales.Count - 5}" : "";
        return head + ": " + string.Join("; ", parts) + more + ".";
    }

    /// <summary>Найти игру в списке по названию из фразы: «сколько стоит холлоу найт» → Hollow Knight.</summary>
    public static GamePrice? Find(IEnumerable<GamePrice> games, string query)
    {
        string q = Norm(query);
        if (q.Length < 2) return null;
        GamePrice? best = null;
        int bestScore = 0;
        foreach (GamePrice g in games)
        {
            string n = Norm(g.Name);
            if (n.Length == 0) continue;
            int score = n == q ? 1000 : n.StartsWith(q) ? 500 - n.Length : n.Contains(q) ? 300 - n.Length : q.Contains(n) ? 200 + n.Length : 0;
            if (score == 0)
            {
                // все слова запроса есть в названии
                string[] words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && words.All(w => n.Contains(w))) score = 100;
                // «baldurs gate 3» и «Baldur's Gate 3»: без пробелов
                else if (n.Replace(" ", "").Contains(q.Replace(" ", ""))) score = 90;
            }
            if (score > bestScore)
            {
                bestScore = score;
                best = g;
            }
        }
        return best;
    }

    /// <summary>Нижний регистр, только буквы, цифры и пробелы.</summary>
    public static string Norm(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in (s ?? "").ToLowerInvariant().Replace('ё', 'е'))
            sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Одна игра голосом: «Hollow Knight сейчас стоит 275 рублей, скидка 50% до 17 дек».</summary>
    public static string SpokenGame(GamePrice g, string country, PriceRecord? record)
    {
        if (g.Unavailable) return $"{g.Name} в этом регионе Steam не продаётся.";
        if (g.Free) return $"{g.Name} бесплатная.";
        if (g.FinalCents == null) return $"У {g.Name} пока нет цены в магазине.";
        string s = $"{g.Name} сейчас стоит {SpokenPrice(g, country)}";
        if (g.OnSale) s += $", скидка {g.DiscountPct}%" + (g.DiscountEnds != null ? " " + Until(g.DiscountEnds) : "");
        if (record?.LowestCents != null && record.LowestCents < g.FinalCents)
            s += $". Самая низкая цена, что я видел, — {record.LowestFormatted}";
        return s + ".";
    }

    /// <summary>Подробно для мозга: каждая игра строкой.</summary>
    public static string Report(IReadOnlyList<GamePrice> games, PriceBook book, DateTimeOffset at)
    {
        if (games.Count == 0) return "Список желаемого пуст или закрыт.";
        var sb = new StringBuilder();
        sb.AppendLine($"Список желаемого Steam (игр: {games.Count}), цены на {at.ToLocalTime():dd.MM HH:mm}, регион {book.Country}:");
        foreach (GamePrice g in games.OrderByDescending(g => g.DiscountPct).Take(80))
        {
            sb.Append("- ").Append(g.Name).Append(": ");
            if (g.Unavailable) sb.Append("не продаётся в регионе");
            else if (g.Free) sb.Append("бесплатно");
            else if (g.FinalCents == null) sb.Append("нет цены (не вышла или снята с продажи)");
            else
            {
                sb.Append(g.Formatted);
                if (g.OnSale) sb.Append($" (скидка {g.DiscountPct}%, было {g.FormattedOriginal}{(g.DiscountEnds != null ? ", " + Until(g.DiscountEnds) : "")})");
                if (book.Games.TryGetValue(g.AppId, out PriceRecord? r) && r.LowestCents != null)
                    sb.Append(r.LowestCents < g.FinalCents ? $"; минимум был {r.LowestFormatted}" : "; это минимум, что плагин видел");
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }
}
