using System.Text.Json;
using RecipeCost.Pricing.Integrations;

namespace RecipeCost.Pricing.Tests;

/// <summary>USDA search requests and ranking, against saved searches in Fixtures/Usda/search.</summary>
public sealed class UsdaSearchTests
{
    [Fact]
    public async Task Requests_a_wide_page_in_one_call()
    {
        var handler = UsdaFixtures.Search("flour");
        var client = UsdaFixtures.CreateClient(handler);

        await client.SearchFoodsAsync("  flour ");

        using var body = JsonDocument.Parse(Assert.Single(handler.RequestBodies)!);
        Assert.Equal("flour", body.RootElement.GetProperty("query").GetString());
        Assert.Equal(200, body.RootElement.GetProperty("pageSize").GetInt32());
        Assert.Equal(
            ["Foundation", "SR Legacy", "Survey (FNDDS)"],
            body.RootElement.GetProperty("dataType").EnumerateArray().Select(item => item.GetString()));
    }

    [Theory]
    // USDA's first 25 for "flour" don't include all-purpose flour, so the staple is added.
    [InlineData("flour", "flour", 168894)]
    // In USDA's 200 it's 107th.
    [InlineData("flour-200", "flour", 168894)]
    // USDA's first 25 for "milk" don't include plain whole milk.
    [InlineData("milk", "milk", 171265)]
    [InlineData("onion", "onion", 170000)]
    [InlineData("butter", "butter", 173410)]
    [InlineData("brown-sugar", "brown sugar", 168833)]
    public async Task Lists_the_reviewed_staple_first(string fixture, string query, int expectedFdcId)
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.Search(fixture));

        var results = await client.SearchFoodsAsync(query);

        Assert.Equal(expectedFdcId, results[0].FdcId);
        Assert.True(results.Count <= 25);
    }

    [Fact]
    public async Task Describes_an_added_staple_from_the_bundled_data()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.Search("flour"));

        var first = (await client.SearchFoodsAsync("flour"))[0];

        Assert.Equal("Wheat flour, white, all-purpose, enriched, bleached", first.Description);
        Assert.Equal("SR Legacy", first.DataType);
    }

    [Fact]
    public async Task Puts_brand_name_foods_after_generic_ones()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.Search("brown-sugar"));

        var topFive = (await client.SearchFoodsAsync("brown sugar")).Take(5);

        Assert.DoesNotContain(topFive, item => item.Description.Contains("QUAKER", StringComparison.Ordinal));
    }

    [Fact]
    public void Bundled_data_loads()
    {
        var data = UsdaSearchData.LoadBundled();

        Assert.Contains(168894, data.SrLegacyFoodsWithVolumePortions);
        Assert.Contains(data.Staples, staple => staple.Name == "All-purpose flour" && staple.FdcId == 168894);
    }
}

/// <summary>Each ranking rule, with made-up results.</summary>
public sealed class UsdaSearchRankerTests
{
    private static UsdaSearchCandidate Food(
        int fdcId,
        string description,
        string dataType = "SR Legacy",
        string? category = null,
        string? brandOwner = null,
        params string[] measures) =>
        new(fdcId, dataType, description, brandOwner, category, measures);

    private static UsdaSearchData Data(int[]? volumeFoods = null, params UsdaStapleFood[] staples) =>
        new((volumeFoods ?? []).ToHashSet(), staples);

    private static int[] Rank(string query, UsdaSearchData data, params UsdaSearchCandidate[] results) =>
        UsdaSearchRanker.Rank(query, results, data).Select(item => item.FdcId).ToArray();

    [Fact]
    public void Adds_a_matching_staple_that_usda_did_not_return()
    {
        var data = Data(staples: new UsdaStapleFood("Long-grain white rice", 9, "SR Legacy", "Rice, white, long-grain"));

        var ranked = Rank("rice", data, Food(1, "Rice, white, medium-grain"), Food(2, "Rice cake"));

        Assert.Equal(9, ranked[0]);
        Assert.Equal(3, ranked.Length);
    }

    [Fact]
    public void Lists_the_closest_staple_name_first()
    {
        var data = Data(staples:
        [
            new UsdaStapleFood("Peanut butter", 2, "SR Legacy", "Peanut butter, smooth style"),
            new UsdaStapleFood("Butter", 1, "SR Legacy", "Butter, salted"),
        ]);

        Assert.Equal([1, 2], Rank("butter", data));
    }

    [Fact]
    public void Matches_a_staple_inside_a_more_specific_query()
    {
        var data = Data(staples: new UsdaStapleFood("All-purpose flour", 7, "SR Legacy", "Wheat flour, white, all-purpose"));

        Assert.Equal([7, 1], Rank("organic all-purpose flour", data, Food(1, "Flour, organic")));
    }

    [Fact]
    public void Puts_results_with_every_query_word_first()
    {
        Assert.Equal([2, 1], Rank("brown sugar", Data(), Food(1, "Sugars, granulated"), Food(2, "Sugars, brown")));
    }

    [Fact]
    public void Puts_brand_names_and_prepared_categories_after_generic_foods()
    {
        var ranked = Rank(
            "brown sugar",
            Data(),
            Food(1, "Cereals, QUAKER, Instant Oatmeal, maple and brown sugar"),
            Food(2, "Brown sugar cookie", category: "Snacks"),
            Food(3, "Sugars, brown"));

        Assert.Equal(3, ranked[0]);
    }

    [Fact]
    public void Does_not_treat_usda_abbreviations_as_brands()
    {
        Assert.Equal([2, 1], Rank("milk", Data(), Food(1, "Milk, KROGER, whole"), Food(2, "Milk, NFS", "Survey (FNDDS)")));
    }

    [Fact]
    public void Puts_cooked_forms_after_foods_as_bought_unless_asked_for()
    {
        var cooked = Food(1, "Garlic, cooked");
        var raw = Food(2, "Garlic, raw");

        Assert.Equal([2, 1], Rank("garlic", Data(), cooked, raw));
        Assert.Equal([1, 2], Rank("garlic cooked", Data(), cooked, raw));
    }

    [Fact]
    public void Puts_foods_with_a_volume_portion_first()
    {
        // SR Legacy volume portions come from the bundled list; FNDDS ones from the result's measures.
        var ranked = Rank(
            "flour",
            Data(volumeFoods: [2]),
            Food(1, "Arrowroot flour"),
            Food(2, "Carob flour"),
            Food(3, "Almond flour", "Foundation"),
            Food(4, "Rice flour", "Survey (FNDDS)", measures: ["Quantity not specified", "1 cup"]));

        Assert.Equal([2, 4, 1, 3], ranked);
    }

    [Fact]
    public void Prefers_descriptions_that_reach_the_query_sooner()
    {
        Assert.Equal([2, 1], Rank("onion", Data(), Food(1, "Soup, onion, dry mix"), Food(2, "Onions, raw")));
    }
}
