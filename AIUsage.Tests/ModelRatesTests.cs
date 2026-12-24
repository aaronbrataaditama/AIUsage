using AIUsage.Pricing;

namespace AIUsage.Tests;

public class ModelRatesTests
{
    [Theory]
    [InlineData("claude-fable-5-2", 8, 40, 0.2)]
    [InlineData("claude-fable-5-1", 10, 50, 0.25)]
    [InlineData("claude-fable-5[1m]", 10, 50, 1)]          // the suffix isn't a minor version
    [InlineData("claude-opus-5-6", 4, 20, 0.2)]
    [InlineData("claude-opus-5", 5, 25, 0.5)]
    [InlineData("claude-opus-4-8", 5, 25, 0.5)]
    [InlineData("claude-opus-4-20250514", 15, 75, 1.5)]
    [InlineData("us.anthropic.claude-opus-4-5-20251101-v1:0", 5, 25, 0.5)]
    [InlineData("claude-sonnet-5-5", 2, 10, 0.1)]
    [InlineData("claude-sonnet-5", 2, 10, 0.2)]
    [InlineData("claude-sonnet-4-6", 3, 15, 0.3)]
    [InlineData("claude-haiku-5-5", 0.1, 0.5, 0.01)]
    [InlineData("claude-haiku-4-5-20251001", 1, 5, 0.1)]
    [InlineData("claude-3-5-haiku-20241022", 0.8, 4, 0.08)]
    [InlineData("opus", 4, 20, 0.2)]                       // bare alias: newest in family
    [InlineData("something-new", 4, 20, 0.2)]
    [InlineData(null, 4, 20, 0.2)]
    [InlineData("<synthetic>", 0, 0, 0)]
    public void For_picks_the_rate_by_family_and_version(string? model, double input, double output, double cacheRead)
    {
        var r = ModelRates.For(model);
        Assert.Equal((input, output, cacheRead), (r.Input, r.Output, r.CacheRead));
    }

    [Fact]
    public void Only_haiku_5_5_charges_more_for_a_long_prompt()
    {
        Assert.Equal(0.5, ModelRates.For("claude-haiku-5-5", longPrompt: true).Input);
        Assert.Equal(1, ModelRates.For("claude-haiku-4-5", longPrompt: true).Input);
        Assert.Equal(4, ModelRates.For("claude-opus-5-6", longPrompt: true).Input);
    }

    [Fact]
    public void Cost_prices_one_hour_cache_writes_above_five_minute_ones()
    {
        var c = ModelRates.Cost("claude-opus-5-6", false, 1_000_000, 1_000_000, 1_000_000, 1_000_000, 1_000_000);

        Assert.Equal(4, c.Input, 6);
        Assert.Equal(20, c.Output, 6);
        Assert.Equal(13, c.CacheWrite, 6);   // 5 (5m) + 8 (1h)
        Assert.Equal(0.2, c.CacheRead, 6);
        Assert.Equal(37.2, c.Total, 6);
    }
}
