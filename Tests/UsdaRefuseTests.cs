using RecipeCost.Pricing.Integrations;

namespace RecipeCost.Pricing.Tests;

/// <summary>Suggestions carry SR28 refuse, joined through the food's ndbNumber.</summary>
public sealed class UsdaRefuseTests
{
    [Fact]
    public void Bundled_refuse_data_loads()
    {
        var data = UsdaRefuseData.LoadBundled();

        Assert.Equal(1944, data.Count);
        Assert.Equal(new UsdaRefuse(10m, "Stem ends, sprouts and defects"), data.Find(11282));
        Assert.Equal(new UsdaRefuse(36m, "Skin"), data.Find(9040));
        // All-purpose flour has no refuse, so it isn't listed.
        Assert.Null(data.Find(20081));
    }

    [Fact]
    public async Task Onion_suggestions_carry_its_refuse()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var suggestions = await client.GetDensitySuggestionsAsync(170000);

        Assert.NotEmpty(suggestions);
        Assert.All(suggestions, suggestion =>
        {
            Assert.Equal(11282, suggestion.NdbNumber);
            Assert.Equal(10m, suggestion.RefusePercent);
            Assert.Equal("Stem ends, sprouts and defects", suggestion.RefuseDescription);
        });
    }

    [Fact]
    public async Task Flour_has_no_refuse()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var cup = Assert.Single(await client.GetDensitySuggestionsAsync(168894));

        Assert.Equal(20081, cup.NdbNumber);
        Assert.Equal(0m, cup.RefusePercent);
        Assert.Null(cup.RefuseDescription);
    }

    [Fact]
    public async Task Survey_foods_have_no_ndb_number_so_no_refuse()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var suggestions = await client.GetDensitySuggestionsAsync(2705385);

        Assert.NotEmpty(suggestions);
        Assert.All(suggestions, suggestion =>
        {
            Assert.Null(suggestion.NdbNumber);
            Assert.Equal(0m, suggestion.RefusePercent);
        });
    }
}
