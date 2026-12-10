using System;
using TokenUsagePlugin;
using Xunit;

namespace CapsulPlugins.Tests;

public class LedgerAndFormatTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Berlin");

    private static UsageRecord R(string utc, long output, string model = "m") =>
        new(DateTimeOffset.Parse(utc), model, new TokenCounts { Output = output, Calls = 1 });

    [Fact]
    public void Ledger_Periods()
    {
        var l = new UsageLedger();
        var today = new DateOnly(2026, 12, 10);
        l.Add("claude", R("2026-12-10T08:00:00Z", 100), Berlin);
        l.Add("claude", R("2026-12-09T23:30:00Z", 50), Berlin);   // в Берлине это уже 10 декабря
        l.Add("claude", R("2026-12-05T12:00:00Z", 20), Berlin);
        l.Add("claude", R("2026-11-30T12:00:00Z", 7, "other"), Berlin);
        l.Add("codex", R("2026-12-10T08:00:00Z", 1000), Berlin);

        Assert.Equal(150, l.Sum("claude", Period.Today, today).Total);
        Assert.Equal(170, l.Sum("claude", Period.Week, today).Total);
        Assert.Equal(170, l.Sum("claude", Period.Month, today).Total);
        Assert.Equal(1000, l.Sum("codex", Period.Today, today).Total);
        Assert.Equal(3, l.Sum("claude", Period.Week, today).Calls);

        long[] d = l.Daily("claude", 14, today);
        Assert.Equal(150, d[13]);
        Assert.Equal(20, d[8]);
        Assert.Equal(7, d[3]);

        l.Trim(today.AddDays(45));
        Assert.True(l.Sum("claude", Period.Month, today).IsEmpty);
    }

    [Fact]
    public void DeepSeek_SpentIgnoresTopUps()
    {
        var d = new DeepSeekLedger();
        var t = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        d.Add(new BalanceSnapshot { At = t, Total = 10.00m });
        d.Add(new BalanceSnapshot { At = t.AddMinutes(15), Total = 9.40m });
        d.Add(new BalanceSnapshot { At = t.AddMinutes(30), Total = 19.40m }); // пополнение
        d.Add(new BalanceSnapshot { At = t.AddMinutes(45), Total = 19.00m });
        Assert.Equal(1.00m, d.Spent(t));
        Assert.Equal(0.40m, d.Spent(t.AddMinutes(40)));
    }

    [Fact]
    public void DeepSeek_SameBalance_DoesNotGrow()
    {
        var d = new DeepSeekLedger();
        var t = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 10; i++) d.Add(new BalanceSnapshot { At = t.AddMinutes(15 * i), Total = 5m });
        Assert.Equal(2, d.Snapshots.Count);
        Assert.Equal(t.AddMinutes(135), d.Last!.At);
    }

    [Fact]
    public void DeepSeek_ParseBalance()
    {
        BalanceSnapshot s = BalanceSnapshot.Parse("""
            {"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"110.00","granted_balance":"10.00","topped_up_balance":"100.00"},
                                                  {"currency":"USD","total_balance":"4.25","granted_balance":"0","topped_up_balance":"4.25"}]}
            """, DateTimeOffset.Now);
        Assert.Equal("USD", s.Currency);
        Assert.Equal(4.25m, s.Total);
    }

    [Theory]
    [InlineData(950, "950")]
    [InlineData(12_400, "12.4k")]
    [InlineData(3_100_000, "3.1M")]
    public void Tokens(long n, string text) => Assert.Equal(text, Format.Tokens(n));

    [Theory]
    [InlineData(12_400_000, "12,4 миллиона токенов")]
    [InlineData(5_000_000, "5 миллионов токенов")]
    [InlineData(1_000_000, "1 миллион токенов")]
    [InlineData(21_000, "21 тысяча токенов")]
    [InlineData(1_500, "1,5 тысячи токенов")]
    [InlineData(3, "3 токена")]
    public void SpokenTokens(long n, string text) => Assert.Equal(text, Format.SpokenTokens(n));

    [Fact]
    public void Until()
    {
        var now = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        Assert.Equal("через 2 ч 14 мин", Format.Until(now.AddMinutes(134), now));
        Assert.Equal("через 40 мин", Format.Until(now.AddMinutes(40), now));
        Assert.Equal("через 3 дн 5 ч", Format.Until(now.AddHours(77), now));
        Assert.Equal("через 2 часа 14 минут", Format.SpokenUntil(now.AddMinutes(134), now));
        Assert.Equal("через 1 день", Format.SpokenUntil(now.AddDays(1), now));
        Assert.Equal("уже сброшен", Format.Until(now.AddMinutes(-1), now));
    }

    [Fact]
    public void Money()
    {
        Assert.Equal("$0.42", Format.Money(0.42m, "USD"));
        Assert.Equal("0,42 доллара", Format.SpokenMoney(0.42m, "USD"));
        Assert.Equal("5 долларов", Format.SpokenMoney(5m, "USD"));
        Assert.Equal("3,1 юаня", Format.SpokenMoney(3.10m, "CNY"));
    }
}
