using System;
using System.Text.Json.Nodes;
using AiLimitsPlugin;
using Xunit;

namespace CapsulPlugins.Tests;

public class ClaudeAuthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

    private const string Creds = """
    {"claudeAiOauth":{"accessToken":"old-access","refreshToken":"old-refresh","expiresAt":1765522800000,
      "scopes":["user:inference","user:profile"],"subscriptionType":"max","rateLimitTier":"default_claude_max_5x"},
     "mcpOAuth":{"server|1":{"accessToken":"mcp-тайна"}}}
    """;

    [Fact]
    public void Parse_ReadsTokensExpiryAndPlan()
    {
        ClaudeCredentials c = ClaudeAuth.Parse(Creds)!;
        Assert.Equal("old-access", c.AccessToken);
        Assert.Equal("old-refresh", c.RefreshToken);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1765522800000), c.ExpiresAt);
        Assert.Equal("max", c.Plan);
    }

    [Fact]
    public void Parse_NoOauth_Null()
    {
        Assert.Null(ClaudeAuth.Parse("""{"mcpOAuth":{}}"""));
        Assert.Null(ClaudeAuth.Parse("""{"claudeAiOauth":{"accessToken":""}}"""));
    }

    [Fact]
    public void Expired_ByExpiresAtWithMargin()
    {
        var c = new ClaudeCredentials("a", "r", Now.AddHours(1), null);
        Assert.False(ClaudeAuth.Expired(c, Now));
        Assert.True(ClaudeAuth.Expired(c with { ExpiresAt = Now.AddMinutes(1) }, Now));
        Assert.True(ClaudeAuth.Expired(c with { ExpiresAt = Now.AddHours(-10) }, Now));
        Assert.False(ClaudeAuth.Expired(c with { ExpiresAt = null }, Now)); // срок неизвестен — решит сервер
    }

    [Fact]
    public void RefreshBody_IsRefreshGrantForClaudeCode()
    {
        JsonNode body = JsonNode.Parse(ClaudeAuth.RefreshBody("old-refresh"))!;
        Assert.Equal("refresh_token", body["grant_type"]!.ToString());
        Assert.Equal("old-refresh", body["refresh_token"]!.ToString());
        Assert.Equal(ClaudeAuth.ClientId, body["client_id"]!.ToString());
    }

    [Fact]
    public void ParseRefresh_ReadsNewTokens()
    {
        ClaudeRefreshResult r = ClaudeAuth.ParseRefresh("""{"token_type":"Bearer","access_token":"new-access","refresh_token":"new-refresh","expires_in":28800,"scope":"user:inference"}""");
        Assert.Equal("new-access", r.AccessToken);
        Assert.Equal("new-refresh", r.RefreshToken);
        Assert.Equal(28800, r.ExpiresInSeconds);
        Assert.Throws<FormatException>(() => ClaudeAuth.ParseRefresh("""{"error":"invalid_grant"}"""));
    }

    [Fact]
    public void Merge_UpdatesTokensAndKeepsEverythingElse()
    {
        var fresh = new ClaudeRefreshResult("new-access", "new-refresh", 28800);
        JsonNode root = JsonNode.Parse(ClaudeAuth.Merge(Creds, "old-refresh", fresh, Now)!)!;
        JsonNode o = root["claudeAiOauth"]!;
        Assert.Equal("new-access", o["accessToken"]!.ToString());
        Assert.Equal("new-refresh", o["refreshToken"]!.ToString());
        Assert.Equal(Now.AddHours(8).ToUnixTimeMilliseconds(), o["expiresAt"]!.GetValue<long>());
        Assert.Equal("max", o["subscriptionType"]!.ToString());
        Assert.Equal("default_claude_max_5x", o["rateLimitTier"]!.ToString());
        Assert.Equal(2, o["scopes"]!.AsArray().Count);
        Assert.Equal("mcp-тайна", root["mcpOAuth"]!["server|1"]!["accessToken"]!.ToString());
    }

    [Fact]
    public void Merge_NoNewRefreshToken_KeepsOld()
    {
        JsonNode o = JsonNode.Parse(ClaudeAuth.Merge(Creds, "old-refresh", new ClaudeRefreshResult("new-access", null, null), Now)!)!["claudeAiOauth"]!;
        Assert.Equal("old-refresh", o["refreshToken"]!.ToString());
        Assert.Equal(1765522800000, o["expiresAt"]!.GetValue<long>());
    }

    [Fact]
    public void Merge_FileChangedMeanwhile_DoesNotOverwrite()
    {
        // Claude Code успел обновить вход сам — в файле уже другой refresh-токен
        Assert.Null(ClaudeAuth.Merge(Creds, "another-refresh", new ClaudeRefreshResult("x", "y", 1), Now));
        Assert.Null(ClaudeAuth.Merge("""{"other":1}""", "old-refresh", new ClaudeRefreshResult("x", "y", 1), Now));
    }

    [Fact]
    public void Apply_GivesFreshCredentials()
    {
        var old = new ClaudeCredentials("a", "r", Now.AddHours(-1), "pro");
        ClaudeCredentials c = ClaudeAuth.Apply(old, new ClaudeRefreshResult("a2", null, 3600), Now);
        Assert.Equal("a2", c.AccessToken);
        Assert.Equal("r", c.RefreshToken);
        Assert.Equal(Now.AddHours(1), c.ExpiresAt);
        Assert.Equal("pro", c.Plan);
    }
}
