using System;
using TokenUsagePlugin;
using Xunit;

namespace CapsulPlugins.Tests;

public class TokenParsersTests
{
    private const string ClaudeLine =
        """{"type":"assistant","timestamp":"2026-12-10T08:15:00.000Z","requestId":"req_1","message":{"id":"msg_1","model":"claude-opus-5-5","usage":{"input_tokens":12,"cache_creation_input_tokens":3000,"cache_read_input_tokens":45000,"output_tokens":800}}}""";

    [Fact]
    public void Claude_Line()
    {
        var r = ClaudeLogParser.ParseLine(ClaudeLine);
        Assert.NotNull(r);
        Assert.Equal("msg_1:req_1", r!.Value.key);
        TokenCounts t = r.Value.record.Tokens;
        Assert.Equal(12, t.Input);
        Assert.Equal(800, t.Output);
        Assert.Equal(45000, t.CacheRead);
        Assert.Equal(3000, t.CacheWrite);
        Assert.Equal(48812, t.Total);
        Assert.Equal("claude-opus-5-5", r.Value.record.Model);
    }

    [Theory]
    [InlineData("""{"type":"user","timestamp":"2026-12-10T08:15:00Z","message":{"usage":{"input_tokens":5}}}""")]
    [InlineData("""{"type":"assistant","timestamp":"2026-12-10T08:15:00Z","message":{"model":"<synthetic>","usage":{"input_tokens":5,"output_tokens":1}}}""")]
    [InlineData("""{"type":"assistant","timestamp":"2026-12-10T08:15:00Z","message":{"usage":{"input_tokens":0,"output_tokens":0}}}""")]
    [InlineData("""{"type":"summary","summary":"usage"}""")]
    public void Claude_Skips(string line) => Assert.Null(ClaudeLogParser.ParseLine(line));

    private static string Token(string time, long input, long cached, long output, long lastInput, long lastCached, long lastOutput) =>
        """{"timestamp":"@0@","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":@1@,"cached_input_tokens":@2@,"output_tokens":@3@,"reasoning_output_tokens":0,"total_tokens":0},"last_token_usage":{"input_tokens":@4@,"cached_input_tokens":@5@,"output_tokens":@6@,"reasoning_output_tokens":0,"total_tokens":0}}}}""".Replace("@0@", time).Replace("@1@", (input).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@2@", (cached).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@3@", (output).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@4@", (lastInput).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@5@", (lastCached).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("@6@", (lastOutput).ToString(System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void Codex_DeltasAndModel()
    {
        var s = new CodexFileState();
        Assert.Null(CodexLogParser.ParseLine("""{"timestamp":"2026-12-10T08:00:00Z","type":"turn_context","payload":{"model":"gpt-5.5-codex"}}""", s));
        Assert.Equal("gpt-5.5-codex", s.Model);

        UsageRecord? a = CodexLogParser.ParseLine(Token("2026-12-10T08:01:00Z", 1000, 400, 100, 1000, 400, 100), s);
        Assert.Equal(600, a!.Value.Tokens.Input);
        Assert.Equal(400, a.Value.Tokens.CacheRead);
        Assert.Equal(100, a.Value.Tokens.Output);
        Assert.Equal("gpt-5.5-codex", a.Value.Model);

        // повтор того же события — не считается
        Assert.Null(CodexLogParser.ParseLine(Token("2026-12-10T08:01:01Z", 1000, 400, 100, 1000, 400, 100), s));

        UsageRecord? b = CodexLogParser.ParseLine(Token("2026-12-10T08:02:00Z", 3000, 1400, 250, 2000, 1000, 150), s);
        Assert.Equal(1000, b!.Value.Tokens.Input);
        Assert.Equal(1000, b.Value.Tokens.CacheRead);
        Assert.Equal(150, b.Value.Tokens.Output);
    }

    [Fact]
    public void Codex_ResumedSession_CountsOnlyLastAnswer()
    {
        var s = new CodexFileState();
        UsageRecord? r = CodexLogParser.ParseLine(Token("2026-12-10T08:01:00Z", 900000, 800000, 50000, 2000, 1500, 300), s);
        Assert.Equal(500, r!.Value.Tokens.Input);
        Assert.Equal(300, r.Value.Tokens.Output);
    }

    [Fact]
    public void Codex_NullInfo_Skipped()
    {
        Assert.Null(CodexLogParser.ParseLine("""{"timestamp":"2026-12-10T08:01:00Z","type":"event_msg","payload":{"type":"token_count","info":null,"rate_limits":{}}}""", new CodexFileState()));
    }
}
