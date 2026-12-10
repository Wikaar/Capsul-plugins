using System;
using AiLimitsPlugin;
using Xunit;

namespace CapsulPlugins.Tests;

public class LimitParsersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Claude_FiveHourAndWeek()
    {
        const string json = """
        {"five_hour":{"utilization":37.0,"resets_at":"2026-12-10T11:30:00+00:00"},
         "seven_day":{"utilization":12.5,"resets_at":"2026-12-14T08:00:00.123456+00:00"},
         "seven_day_opus":null,"seven_day_sonnet":{"utilization":4,"resets_at":null},
         "extra_usage":{"is_enabled":false}}
        """;
        ServiceLimits l = LimitParsers.ParseClaude(json, Now);
        Assert.Equal(3, l.Windows.Count);
        Assert.Equal(37.0, l.Short!.UsedPercent);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 11, 30, 0, TimeSpan.Zero), l.Short.ResetsAt);
        Assert.Equal(12.5, l.Week!.UsedPercent);
        Assert.Equal("Неделя · Sonnet", l.Windows[2].Title);
        Assert.Null(l.Windows[2].ResetsAt);
    }

    [Fact]
    public void Claude_NoWindows_Throws()
    {
        Assert.Throws<FormatException>(() => LimitParsers.ParseClaude("""{"five_hour":null,"seven_day":null}""", Now));
    }

    [Fact]
    public void Claude_ClampsPercent()
    {
        ServiceLimits l = LimitParsers.ParseClaude("""{"five_hour":{"utilization":104.2,"resets_at":null}}""", Now);
        Assert.Equal(100, l.Short!.UsedPercent);
    }

    [Fact]
    public void Codex_BackendShape()
    {
        long reset = Now.AddHours(2).ToUnixTimeSeconds();
        string json = """
        {"plan_type":"plus","rate_limit":{"allowed":true,
          "primary_window":{"used_percent":42,"limit_window_seconds":18000,"reset_at":@0@},
          "secondary_window":{"used_percent":7,"limit_window_seconds":604800,"reset_after_seconds":86400}}}
        """.Replace("@0@", (reset).ToString(System.Globalization.CultureInfo.InvariantCulture));
        ServiceLimits l = LimitParsers.ParseCodexUsage(json, Now);
        Assert.Equal("plus", l.Plan);
        Assert.Equal(42, l.Short!.UsedPercent);
        Assert.Equal(300, l.Short.WindowMinutes);
        Assert.Equal(Now.AddHours(2), l.Short.ResetsAt);
        Assert.Equal(7, l.Week!.UsedPercent);
        Assert.Equal(Now.AddDays(1), l.Week.ResetsAt);
    }

    [Fact]
    public void Codex_LogLine()
    {
        long reset = Now.AddMinutes(90).ToUnixTimeSeconds();
        string line = """{"timestamp":"2026-12-10T09:00:00.000Z","type":"event_msg","payload":{"type":"token_count","info":null,"rate_limits":{"primary":{"used_percent":55.0,"window_minutes":300,"resets_at":@0@},"secondary":{"used_percent":20.0,"window_minutes":10080,"resets_at":@1@},"plan_type":"pro"}}}""".Replace("@0@", (reset).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@1@", (reset + 86400).ToString(System.Globalization.CultureInfo.InvariantCulture));
        ServiceLimits? l = LimitParsers.ParseCodexLogLine(line);
        Assert.NotNull(l);
        Assert.Equal("из журнала Codex", l!.Source);
        Assert.Equal(55, l.Short!.UsedPercent);
        Assert.Equal(Now.AddMinutes(90), l.Short.ResetsAt);
        Assert.Equal("Неделя", l.Week!.Title);
        Assert.Equal("pro", l.Plan);
    }

    [Fact]
    public void Codex_OldLogLine_ResetsInSeconds()
    {
        const string line = """{"timestamp":"2026-12-10T09:00:00Z","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":10,"window_minutes":299,"resets_in_seconds":600}}}}""";
        ServiceLimits? l = LimitParsers.ParseCodexLogLine(line);
        Assert.Equal(Now.AddMinutes(10), l!.Short!.ResetsAt);
    }

    [Theory]
    [InlineData("""{"type":"turn_context","payload":{"model":"gpt-5"}}""")]
    [InlineData("""{"type":"event_msg","payload":{"type":"agent_message","message":"rate_limits"}}""")]
    [InlineData("не json rate_limits")]
    public void Codex_OtherLines_Null(string line) => Assert.Null(LimitParsers.ParseCodexLogLine(line));

    [Theory]
    [InlineData(300, true, "5h")]
    [InlineData(10080, false, "week")]
    [InlineData(null, false, "week")]
    [InlineData(60, true, "5h")]
    public void WindowNames(int? minutes, bool primary, string key) => Assert.Equal(key, LimitParsers.WindowName(minutes, primary).key);
}
