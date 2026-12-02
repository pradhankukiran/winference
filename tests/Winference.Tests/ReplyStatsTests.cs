using Winference.Core.Runtime;

namespace Winference.Tests;

public class ReplyStatsTests
{
    [Fact]
    public void Rate_counts_tokens_after_the_first_word()
    {
        var rate = ReplyStats.Rate(new GenerationUsage(CompletionTokens: 101), deltas: 101, TimeSpan.FromSeconds(2));

        Assert.Equal(50, rate!.Value, 3);
    }

    [Fact]
    public void Rate_prefers_the_speed_reported_by_the_engine()
    {
        var rate = ReplyStats.Rate(new GenerationUsage(CompletionTokens: 20, DecodeTokensPerSecond: 12.5), deltas: 20, TimeSpan.FromSeconds(2));

        Assert.Equal(12.5, rate);
    }

    [Fact]
    public void Rate_is_unknown_for_a_reply_too_short_to_time()
    {
        Assert.Null(ReplyStats.Rate(null, deltas: 1, TimeSpan.FromSeconds(2)));
        Assert.Null(ReplyStats.Rate(null, deltas: 5, TimeSpan.FromSeconds(0.01)));
        Assert.Null(ReplyStats.Rate(new GenerationUsage(DecodeTokensPerSecond: double.NaN), deltas: 5, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Describe_lists_speed_tokens_and_waiting()
    {
        var line = ReplyStats.Describe(new GenerationUsage(CompletionTokens: 40), deltas: 40,
            writing: TimeSpan.FromSeconds(2), waiting: TimeSpan.FromSeconds(0.4), session: null);

        Assert.Contains("19.5 tokens/s", line);
        Assert.Contains("40 tokens", line);
        Assert.Contains("first word in 0.4s", line);
    }

    [Fact]
    public void Describe_without_a_measured_speed_still_reports_tokens()
    {
        var line = ReplyStats.Describe(null, deltas: 1, writing: TimeSpan.FromSeconds(2),
            waiting: TimeSpan.FromSeconds(0.2), session: null);

        Assert.DoesNotContain("tokens/s", line);
        Assert.Contains("1 tokens", line);
    }
}
