using Microsoft.Extensions.Configuration;
using OMMS.Models;
using OMMS.Services;

namespace OMMS.Tests;

/// <summary>会話を保存したまま送信範囲だけを制限し、長い発言やUnicodeも壊さないことを確認する。</summary>
public sealed class BedrockRagContextPolicyTests
{
    private static BedrockRagContextPolicy Policy(params (string Key, string Value)[] values) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("BedrockRag:" + v.Key, v.Value))).Build());

    [Fact]
    public void LatestExchanges_AreSelectedWithoutChangingFullHistory()
    {
        var history = Enumerable.Range(1, 30).SelectMany(i => new[]
        {
            new BedrockRagTurn("user", $"q{i}", []), new BedrockRagTurn("assistant", $"a{i}", [])
        }).ToArray();
        var window = Policy().SelectHistory(history);
        Assert.Equal(6, window.IncludedExchanges); Assert.Equal(24, window.OmittedExchanges);
        Assert.Equal("q25", window.Messages[0].Text); Assert.Equal("a30", window.Messages[^1].Text);
        Assert.Equal(60, history.Length); Assert.Equal("q1", history[0].Text);
        Assert.True(window.Limited); Assert.False(window.Shortened);
    }

    [Fact]
    public void CharacterBudget_ShortensNewestExchangeAndPreservesBothRoles()
    {
        var question = new string('q', 127) + "😀" + new string('q', 500);
        BedrockRagTurn[] history = [new("user", question, []), new("assistant", new string('a', 800), [])];
        var window = Policy(("MaxHistoryCharacters", "256")).SelectHistory(history);
        Assert.True(window.Shortened); Assert.True(window.Limited); Assert.Equal(1, window.IncludedExchanges);
        Assert.True(window.Messages.Sum(m => m.Text.Length) <= 256);
        Assert.All(window.Messages, m => Assert.NotEmpty(m.Text));
        Assert.DoesNotContain('\ud83d', window.Messages[0].Text);
        Assert.Equal(question, history[0].Text);
    }

    [Fact]
    public void Limits_AreClampedAndEmptyHistoryIsValid()
    {
        var policy = Policy(("HistoryExchanges", "999"), ("MaxHistoryCharacters", "1"),
            ("MaxSourceCharacters", "999999"), ("MaxContextCharacters", "999999"),
            ("NumberOfResults", "999"), ("MaxOutputTokens", "999999"), ("RewriteMaxOutputTokens", "999999"));
        Assert.Equal(20, policy.HistoryExchanges); Assert.Equal(256, policy.MaxHistoryCharacters);
        Assert.Equal(10_000, policy.MaxSourceCharacters); Assert.Equal(20_000, policy.MaxContextCharacters);
        Assert.Equal(10, policy.NumberOfResults); Assert.Equal(2000, policy.MaxOutputTokens); Assert.Equal(256, policy.RewriteMaxOutputTokens);
        Assert.Empty(policy.SelectHistory([]).Messages);
    }

    [Fact]
    public void IncompleteOrBlankHistory_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => Policy().SelectHistory([new("user", "q", [])]));
        Assert.Throws<ArgumentException>(() => Policy().SelectHistory([new("user", "q", []), new("assistant", " ", [])]));
    }
}
