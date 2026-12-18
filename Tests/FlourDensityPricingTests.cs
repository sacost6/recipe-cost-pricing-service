using RecipeCost.Pricing.Application;

namespace RecipeCost.Pricing.Tests;

/// <summary>Phase 1's "done when": a cup of flour is costed against a bag sold by weight.</summary>
public sealed class FlourDensityPricingTests
{
    private static readonly UnitDefinition Cup = new(10, "volume", 236.5882365m);
    private static readonly UnitDefinition Pound = new(5, "weight", 453.59237m);

    [Fact]
    public async Task Costs_one_cup_of_flour_as_125_grams_of_a_5_lb_bag()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());
        var cup = Assert.Single(await client.GetDensitySuggestionsAsync(168894));
        // ingredient_densities stores the density with 9 decimal places.
        var storedDensity = decimal.Round(cup.DensityGramsPerMl, 9);
        var bag = new ProductCandidate(
            "p1",
            "All-purpose flour, 5 lb",
            "flour",
            5m,
            Pound,
            new PriceObservation("price1", "p1", 10.00m, "USD", null, "manual"));

        var result = new PricingCalculator().CalculateRecipeCost(
            [new RecipeLineInput("line1", "flour", 1m, Cup, storedDensity, [bag], [])],
            servings: 1);

        var line = Assert.Single(result.Lines);
        // 125 g is 0.2756 lb, or 5.51% of the bag: $0.55 of $10.00.
        Assert.Equal(0.55m, line.Cost);
        Assert.Null(line.Issue);
        Assert.Empty(line.SkippedProducts);
    }

    [Fact]
    public void Asks_for_density_when_the_cup_has_none()
    {
        var bag = new ProductCandidate(
            "p1",
            "All-purpose flour, 5 lb",
            "flour",
            5m,
            Pound,
            new PriceObservation("price1", "p1", 10.00m, "USD", null, "manual"));

        var result = new PricingCalculator().CalculateRecipeCost(
            [new RecipeLineInput("line1", "flour", 1m, Cup, null, [bag], [])],
            servings: 1);

        var line = Assert.Single(result.Lines);
        Assert.Equal("missing_conversion", line.Issue);
        Assert.Equal([new SkippedProduct("p1", ConversionGaps.Density)], line.SkippedProducts);
    }
}
