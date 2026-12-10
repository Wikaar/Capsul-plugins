using System;
using System.Collections.Generic;
using System.Linq;
using SteamWishlistPlugin;
using Xunit;

namespace CapsulPlugins.Tests;

public class SteamWishlistTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    // ---------- профиль ----------

    [Theory]
    [InlineData("76561197960287930", "76561197960287930", null)]
    [InlineData("https://steamcommunity.com/profiles/76561197960287930/", "76561197960287930", null)]
    [InlineData("steamcommunity.com/profiles/76561197960287930/wishlist", "76561197960287930", null)]
    [InlineData("https://steamcommunity.com/id/gabelogannewell", null, "gabelogannewell")]
    [InlineData("  my_name-1  ", null, "my_name-1")]
    public void Profile_Parsed(string input, string? id, string? vanity)
    {
        (string? i, string? v) = SteamParsers.ParseProfile(input);
        Assert.Equal(id, i);
        Assert.Equal(vanity, v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("https://store.steampowered.com/app/620")]
    public void Profile_Bad_Throws(string input)
    {
        Assert.Throws<FormatException>(() => SteamParsers.ParseProfile(input));
    }

    [Fact]
    public void ProfileXml_SteamId()
    {
        Assert.Equal("76561197960287930", SteamParsers.ParseProfileXml("<profile><steamID64>76561197960287930</steamID64><steamID><![CDATA[Rabscuttle]]></steamID></profile>"));
        Assert.Throws<FormatException>(() => SteamParsers.ParseProfileXml("<response><error><![CDATA[The specified profile could not be found.]]></error></response>"));
    }

    // ---------- ответы Steam ----------

    [Fact]
    public void Wishlist_Items()
    {
        List<WishlistEntry> l = SteamParsers.ParseWishlist("""
        {"response":{"items":[{"appid":367520,"priority":1,"date_added":1700000000},{"appid":1245620,"priority":0,"date_added":1710000000}]}}
        """);
        Assert.Equal(2, l.Count);
        Assert.Equal(367520u, l[0].AppId);
        Assert.Equal(1, l[0].Priority);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), l[0].Added);
    }

    [Fact]
    public void Wishlist_PrivateIsEmpty()
    {
        Assert.Empty(SteamParsers.ParseWishlist("""{"response":{}}"""));
    }

    // настоящий ответ GetItems (регион RU, 10.12.2026), сокращён
    private const string Items = """
    {"response":{"store_items":[
     {"item_type":0,"id":1091500,"success":15,"visible":false,"unvailable_for_country_restriction":true,"name":"Cyberpunk 2077","appid":1091500},
     {"item_type":0,"id":367520,"success":1,"visible":true,"name":"Hollow Knight","appid":367520,"type":0,
      "best_purchase_option":{"packageid":66613,"final_price_in_cents":"27500","original_price_in_cents":"55000","formatted_final_price":"275 руб",
       "formatted_original_price":"550 руб","discount_pct":50,"active_discounts":[{"discount_amount":"27500","discount_end_date":1797271200}]}},
     {"item_type":0,"id":1245620,"success":1,"visible":true,"name":"ELDEN RING","appid":1245620,
      "best_purchase_option":{"packageid":440408,"final_price_in_cents":"359900","formatted_final_price":"3599 руб"}},
     {"item_type":0,"id":730,"success":1,"visible":true,"name":"Counter-Strike 2","appid":730,"is_free":true},
     {"item_type":0,"id":271590,"success":1,"visible":true,"name":"Grand Theft Auto V Legacy","appid":271590,"unlisted":true}
    ]}}
    """;

    [Fact]
    public void Items_PricesDiscountsAndFlags()
    {
        List<GamePrice> l = SteamParsers.ParseItems(Items);
        Assert.Equal(5, l.Count);

        GamePrice cp = l[0];
        Assert.True(cp.Unavailable);
        Assert.False(cp.HasPrice);

        GamePrice hk = l[1];
        Assert.Equal("Hollow Knight", hk.Name);
        Assert.Equal(27500, hk.FinalCents);
        Assert.Equal(55000, hk.OriginalCents);
        Assert.Equal(50, hk.DiscountPct);
        Assert.True(hk.OnSale);
        Assert.Equal("550 руб", hk.FormattedOriginal);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797271200), hk.DiscountEnds);

        GamePrice er = l[2];
        Assert.False(er.OnSale);
        Assert.Equal(359900, er.FinalCents);
        Assert.Null(er.DiscountEnds);

        Assert.True(l[3].Free);
        Assert.False(l[3].HasPrice);
        Assert.Null(l[4].FinalCents);
        Assert.False(l[4].HasPrice);
    }

    // ---------- карточки ----------

    private static GamePrice G(uint id, long cents, int pct = 0, long? endUnix = null, string name = "") => new()
    {
        AppId = id,
        Name = name.Length > 0 ? name : "Game " + id,
        FinalCents = cents,
        OriginalCents = pct > 0 ? cents * 100 / (100 - pct) : null,
        DiscountPct = pct,
        Formatted = cents / 100 + " руб",
        FormattedOriginal = pct > 0 ? cents * 100 / (100 - pct) / 100 + " руб" : "",
        DiscountEnds = endUnix != null ? DateTimeOffset.FromUnixTimeSeconds(endUnix.Value) : null,
    };

    private static List<PriceAlert> Run(PriceBook b, AlertMode mode, params GamePrice[] prices) =>
        b.Update(prices, "RU", mode, 50, Now);

    [Fact]
    public void Smart_FirstRunIsSilent_ThenNewSaleAlertsOnce()
    {
        var b = new PriceBook();
        Assert.Empty(Run(b, AlertMode.Smart, G(1, 50000, 25, 100), G(2, 100000)));
        // та же скидка — молчим
        Assert.Empty(Run(b, AlertMode.Smart, G(1, 50000, 25, 100), G(2, 100000)));
        // на вторую игру началась скидка
        List<PriceAlert> a = Run(b, AlertMode.Smart, G(1, 50000, 25, 100), G(2, 70000, 30, 200));
        Assert.Single(a);
        Assert.Equal(2u, a[0].Game.AppId);
        Assert.True(a[0].NewLow);
        Assert.Empty(Run(b, AlertMode.Smart, G(1, 50000, 25, 100), G(2, 70000, 30, 200)));
    }

    [Fact]
    public void Smart_DeeperDiscountAlerts_ExtendedSameDiscountDoesNot()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000));
        Assert.Single(Run(b, AlertMode.Smart, G(1, 75000, 25, 100)));
        // ту же скидку продлили — молчим
        Assert.Empty(Run(b, AlertMode.Smart, G(1, 75000, 25, 300)));
        // скидку увеличили
        Assert.Single(Run(b, AlertMode.Smart, G(1, 50000, 50, 300)));
    }

    [Fact]
    public void Smart_SaleEndsAndReturns_AlertsAgain()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000));
        Assert.Single(Run(b, AlertMode.Smart, G(1, 50000, 50, 100)));
        Assert.Empty(Run(b, AlertMode.Smart, G(1, 100000)));
        List<PriceAlert> a = Run(b, AlertMode.Smart, G(1, 50000, 50, 900));
        Assert.Single(a);
        Assert.False(a[0].NewLow); // такая цена уже была
    }

    [Fact]
    public void Smart_PriceCutWithoutSale_IsNewLow()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000));
        List<PriceAlert> a = Run(b, AlertMode.Smart, G(1, 80000));
        Assert.Single(a);
        Assert.True(a[0].NewLow);
        Assert.Equal(100000, a[0].WasCents);
    }

    [Fact]
    public void NewGameAddedOnSale_Alerts_ButNotOnFirstRun()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000));
        Assert.Single(Run(b, AlertMode.Smart, G(1, 100000), G(2, 30000, 70, 100)));
    }

    [Fact]
    public void AnyDrop_EveryDecrease()
    {
        var b = new PriceBook();
        Run(b, AlertMode.AnyDrop, G(1, 100000));
        Assert.Single(Run(b, AlertMode.AnyDrop, G(1, 99000)));
        Assert.Empty(Run(b, AlertMode.AnyDrop, G(1, 99000)));
        Assert.Empty(Run(b, AlertMode.AnyDrop, G(1, 120000)));
        Assert.Single(Run(b, AlertMode.AnyDrop, G(1, 110000)));
    }

    [Fact]
    public void Threshold_OnlyBigDiscounts()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Threshold, G(1, 100000));
        Assert.Empty(Run(b, AlertMode.Threshold, G(1, 80000, 20, 100)));
        Assert.Single(Run(b, AlertMode.Threshold, G(1, 40000, 60, 100)));
        Assert.Empty(Run(b, AlertMode.Threshold, G(1, 40000, 60, 100)));
    }

    [Fact]
    public void RegionChange_ResetsMemory_Silently()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000));
        Assert.Empty(b.Update(new[] { G(1, 500, 50, 100) }, "US", AlertMode.Smart, 50, Now));
        Assert.Equal("US", b.Country);
        Assert.Equal(500, b.Games[1].LowestCents);
    }

    [Fact]
    public void RemovedFromWishlist_Forgotten_UnpricedIgnored()
    {
        var b = new PriceBook();
        Run(b, AlertMode.Smart, G(1, 100000), G(2, 100000));
        Run(b, AlertMode.Smart, G(1, 100000), new GamePrice { AppId = 3, Name = "Soon" });
        Assert.True(b.Games.ContainsKey(1));
        Assert.False(b.Games.ContainsKey(2));
        Assert.False(b.Games.ContainsKey(3));
    }

    // ---------- тексты ----------

    [Fact]
    public void AlertCard_OneAndMany()
    {
        var one = new List<PriceAlert> { new(G(1, 27500, 50, null, "Hollow Knight"), true, 55000) };
        (string title, string text) = WishlistText.AlertCard(one);
        Assert.Equal("Скидка в Steam", title);
        Assert.Equal("Hollow Knight: −50%, 275 руб вместо 550 руб. Самая низкая цена, что я видел.", text);

        var many = Enumerable.Range(1, 5).Select(i => new PriceAlert(G((uint)i, 10000, 50), false, null)).ToList();
        (title, text) = WishlistText.AlertCard(many);
        Assert.Equal("Скидки в Steam: 5 игр", title);
        Assert.EndsWith("И ещё 2 игры.", text);
    }

    [Fact]
    public void SpokenSales()
    {
        var games = new List<GamePrice> { G(1, 359900, name: "ELDEN RING"), G(2, 27500, 50, null, "Hollow Knight"), G(3, 24900, 75, null, "Dead Cells") };
        Assert.Equal("Из 3 игр со скидкой 2: Dead Cells — минус 75%, 249 рублей; Hollow Knight — минус 50%, 275 рублей.",
            WishlistText.SpokenSales(games, "RU"));
        Assert.Equal("Из 1 игры в списке желаемого скидок сейчас нет.", WishlistText.SpokenSales(new[] { G(1, 100) }, "RU"));
        Assert.Contains("249 руб", WishlistText.SpokenSales(games, "TR")); // валюту не знаем — как в магазине
    }

    [Theory]
    [InlineData("hollow knight", 2u)]
    [InlineData("элден ринг", 0u)]
    [InlineData("elden", 1u)]
    [InlineData("Baldur's Gate", 4u)]
    [InlineData("baldurs gate 3", 4u)]
    [InlineData("dead", 3u)]
    public void Find_ByName(string q, uint expected)
    {
        var games = new List<GamePrice>
        {
            G(1, 1, name: "ELDEN RING"), G(2, 1, name: "Hollow Knight"), G(3, 1, name: "Dead Cells"), G(4, 1, name: "Baldur's Gate 3"),
        };
        Assert.Equal(expected, WishlistText.Find(games, q)?.AppId ?? 0u);
    }

    [Fact]
    public void SpokenGame_LowestMentioned()
    {
        var r = new PriceRecord { LowestCents = 20000, LowestFormatted = "200 руб" };
        Assert.Equal("Hollow Knight сейчас стоит 550 рублей. Самая низкая цена, что я видел, — 200 руб.",
            WishlistText.SpokenGame(G(2, 55000, name: "Hollow Knight"), "RU", r));
        Assert.Equal("Cyberpunk 2077 в этом регионе Steam не продаётся.",
            WishlistText.SpokenGame(new GamePrice { AppId = 1, Name = "Cyberpunk 2077", Unavailable = true }, "RU", null));
    }

    [Fact]
    public void SpokenMoney_Rubles()
    {
        Assert.Equal("1 рубль", Format.SpokenMoney(1m, "RUB"));
        Assert.Equal("3599 рублей", Format.SpokenMoney(3599m, "RUB"));
        Assert.Equal("22 рубля", Format.SpokenMoney(22m, "RUB"));
        Assert.Equal("500 тенге", Format.SpokenMoney(500m, "KZT"));
    }
}
