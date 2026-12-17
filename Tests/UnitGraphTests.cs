using System.Text.Json;
using RecipeCost.Pricing.Application;

namespace RecipeCost.Pricing.Tests;

/// <summary>Units as the dev database defines them.</summary>
internal static class Units
{
    public static readonly UnitDefinition Gram = new(1, "weight", 1m);
    public static readonly UnitDefinition Milliliter = new(2, "volume", 1m);
    public static readonly UnitDefinition Each = new(3, "count", 1m);
    public static readonly UnitDefinition Pound = new(7, "weight", 453.59237m);
    public static readonly UnitDefinition Tablespoon = new(10, "volume", 14.786764781m);
    public static readonly UnitDefinition Cup = new(12, "volume", 236.5882365m);
    public static readonly UnitDefinition Dozen = new(16, "count", 12m);

    public static readonly UnitDefinition[] All = [Gram, Milliliter, Each, Pound, Tablespoon, Cup, Dozen];

    public static ProductCandidate Product(string id, string ingredientId, decimal quantity, UnitDefinition unit, decimal? price) =>
        new(
            id,
            $"Product {id}",
            ingredientId,
            quantity,
            unit,
            price is null ? null : new PriceObservation($"price-{id}", id, price.Value, "USD", null, "manual"));
}

public sealed class UnitGraphTests
{
    private static IngredientConversionData Ingredient(
        decimal? density = null,
        decimal refuse = 0m,
        params UnitConversion[] conversions) =>
        new("i1", conversions, density, refuse);

    private static ConversionOutcome Resolve(UnitDefinition from, UnitDefinition to, IngredientConversionData ingredient) =>
        new UnitGraph(Units.All).Resolve(from.UnitId, to.UnitId, ingredient);

    // The graph multiplies along a route, so the last of decimal's 28 digits can differ from a direct division.
    private static decimal Round(decimal value) => decimal.Round(value, 12);

    [Fact]
    public void Standard_factors_convert_within_a_measure()
    {
        var outcome = Resolve(Units.Cup, Units.Tablespoon, Ingredient());

        Assert.Equal(ConversionRoutes.Standard, outcome.Route);
        Assert.Equal(16m, decimal.Round(outcome.Factor, 6));
    }

    [Fact]
    public void An_own_conversion_chains_through_standard_units()
    {
        // 1 cup = 200 g, and grams reach pounds by their standard factor.
        var outcome = Resolve(Units.Cup, Units.Pound, Ingredient(conversions: new UnitConversion("i1", 12, 1, 200m)));

        Assert.Equal(ConversionRoutes.IngredientConversion, outcome.Route);
        Assert.Equal(Round(200m / 453.59237m), Round(outcome.Factor));
    }

    [Fact]
    public void An_own_conversion_works_in_both_directions()
    {
        var outcome = Resolve(Units.Pound, Units.Cup, Ingredient(conversions: new UnitConversion("i1", 12, 1, 200m)));

        Assert.Equal(ConversionRoutes.IngredientConversion, outcome.Route);
        Assert.Equal(2.267961850m, decimal.Round(outcome.Factor, 9));
    }

    [Fact]
    public void Conversions_for_other_ingredients_are_ignored()
    {
        var outcome = Resolve(Units.Cup, Units.Pound, Ingredient(conversions: new UnitConversion("other", 12, 1, 200m)));

        Assert.False(outcome.Converts);
        Assert.Equal(ConversionGaps.Density, outcome.Missing);
    }

    [Fact]
    public void Own_conversions_win_over_density()
    {
        var outcome = Resolve(
            Units.Cup,
            Units.Pound,
            Ingredient(density: 0.5m, conversions: new UnitConversion("i1", 12, 1, 200m)));

        Assert.Equal(ConversionRoutes.IngredientConversion, outcome.Route);
        Assert.Equal(Round(200m / 453.59237m), Round(outcome.Factor));
    }

    [Fact]
    public void Standard_factors_win_over_an_own_conversion_within_a_measure()
    {
        var outcome = Resolve(Units.Cup, Units.Milliliter, Ingredient(conversions: new UnitConversion("i1", 12, 2, 240m)));

        Assert.Equal(ConversionRoutes.Standard, outcome.Route);
        Assert.Equal(236.5882365m, outcome.Factor);
    }

    [Fact]
    public void Density_links_volume_and_weight()
    {
        var outcome = Resolve(Units.Cup, Units.Gram, Ingredient(density: 0.528344105m));

        Assert.Equal(ConversionRoutes.Density, outcome.Route);
        Assert.Equal(125m, decimal.Round(outcome.Factor, 3));
    }

    [Fact]
    public void Refuse_turns_edible_volume_into_weight_as_bought()
    {
        // A cup of chopped onion is 160 g. With 10% refuse, that takes 177.8 g of onions as bought.
        var outcome = Resolve(Units.Cup, Units.Gram, Ingredient(density: 0.67628m, refuse: 10m));

        Assert.Equal(ConversionRoutes.Density, outcome.Route);
        Assert.Equal(177.78m, decimal.Round(outcome.Factor, 2));
    }

    [Fact]
    public void Refuse_does_not_change_conversions_without_density()
    {
        var outcome = Resolve(Units.Gram, Units.Pound, Ingredient(density: 0.67628m, refuse: 10m));

        Assert.Equal(ConversionRoutes.Standard, outcome.Route);
        Assert.Equal(Round(1m / 453.59237m), Round(outcome.Factor));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(100)]
    public void Rejects_refuse_outside_0_to_under_100(int refuse)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Resolve(Units.Cup, Units.Gram, Ingredient(density: 0.5m, refuse: refuse)));
    }

    [Fact]
    public void Volume_against_weight_needs_a_density()
    {
        Assert.Equal(ConversionGaps.Density, Resolve(Units.Cup, Units.Pound, Ingredient()).Missing);
        Assert.Equal(ConversionGaps.Density, Resolve(Units.Pound, Units.Cup, Ingredient()).Missing);
    }

    [Fact]
    public void Counts_against_weight_need_an_item_weight()
    {
        Assert.Equal(ConversionGaps.ItemWeight, Resolve(Units.Each, Units.Pound, Ingredient()).Missing);
        Assert.Equal(ConversionGaps.ItemWeight, Resolve(Units.Pound, Units.Each, Ingredient(density: 0.5m)).Missing);
    }

    [Fact]
    public void Counts_against_volume_ask_for_the_item_weight_first()
    {
        Assert.Equal(ConversionGaps.ItemWeight, Resolve(Units.Each, Units.Cup, Ingredient()).Missing);
        Assert.Equal(ConversionGaps.ItemWeight, Resolve(Units.Each, Units.Cup, Ingredient(density: 0.5m)).Missing);
    }

    [Fact]
    public void An_own_count_conversion_needs_no_item_weight()
    {
        // 1 each = 150 g, so a dozen reaches pounds.
        var outcome = Resolve(Units.Dozen, Units.Pound, Ingredient(conversions: new UnitConversion("i1", 3, 1, 150m)));

        Assert.Equal(ConversionRoutes.IngredientConversion, outcome.Route);
        Assert.Equal(Round(12m * 150m / 453.59237m), Round(outcome.Factor));
    }

    [Fact]
    public void Reports_no_route_when_nothing_could_link_the_units()
    {
        // Unit 99 isn't in the graph, so it has no measure to link through.
        var outcome = new UnitGraph(Units.All).Resolve(99, Units.Gram.UnitId, Ingredient(density: 0.5m));

        Assert.Equal(ConversionGaps.Route, outcome.Missing);
    }
}

public sealed class CalculatorConversionTests
{
    private static readonly PricingCalculator Calculator = new();

    [Fact]
    public void A_cup_to_gram_conversion_prices_a_product_sold_in_pounds()
    {
        var bag = Units.Product("p1", "sugar", 4m, Units.Pound, 3.29m);
        var line = new RecipeLineInput(
            "line1", "sugar", 2m, Units.Cup, null, [bag], [new UnitConversion("sugar", 12, 1, 200m)]);

        var result = Calculator.CalculateRecipeCost([line], 1, Units.All);

        var costed = Assert.Single(result.Lines);
        // 2 cups = 400 g = 0.882 lb, which is 22% of the 4 lb bag: $0.73 of $3.29.
        Assert.Equal(0.73m, costed.Cost);
        Assert.Null(costed.Issue);
        Assert.Empty(costed.SkippedProducts);
    }

    [Fact]
    public void Without_the_unit_list_a_conversion_cannot_reach_units_no_line_uses()
    {
        var bag = Units.Product("p1", "sugar", 4m, Units.Pound, 3.29m);
        var line = new RecipeLineInput(
            "line1", "sugar", 2m, Units.Cup, null, [bag], [new UnitConversion("sugar", 12, 1, 200m)]);

        var result = Calculator.CalculateRecipeCost([line], 1);

        var costed = Assert.Single(result.Lines);
        Assert.Equal("missing_conversion", costed.Issue);
        Assert.Equal([new SkippedProduct("p1", ConversionGaps.Density)], costed.SkippedProducts);
    }

    [Fact]
    public void A_cup_of_chopped_onion_includes_its_refuse()
    {
        var bag = Units.Product("p1", "onion", 3m, Units.Pound, 2.99m);
        var withRefuse = new RecipeLineInput("line1", "onion", 1m, Units.Cup, 0.67628m, [bag], [], RefusePercent: 10m);
        var withoutRefuse = withRefuse with { RecipeIngredientId = "line2", RefusePercent = 0m };

        var result = Calculator.CalculateRecipeCost([withRefuse, withoutRefuse], 1, Units.All);

        // 160 g eaten takes 177.8 g as bought: 13.1% of a 3 lb bag ($0.39) instead of 11.8% ($0.35).
        Assert.Equal(0.39m, result.Lines[0].Cost);
        Assert.Equal(0.35m, result.Lines[1].Cost);
    }

    [Fact]
    public void Lists_each_skipped_product_with_what_it_needs()
    {
        var byWeight = Units.Product("by-weight", "flour", 5m, Units.Pound, 4.00m);
        var byCount = Units.Product("by-count", "flour", 1m, Units.Each, 3.00m);
        var byVolume = Units.Product("by-volume", "flour", 4m, Units.Cup, 2.00m);
        var unpriced = Units.Product("unpriced", "flour", 2m, Units.Pound, null);
        var line = new RecipeLineInput(
            "line1", "flour", 1m, Units.Cup, null, [byWeight, byCount, byVolume, unpriced], []);

        var result = Calculator.CalculateRecipeCost([line], 1, Units.All);

        var costed = Assert.Single(result.Lines);
        Assert.Equal("by-volume", costed.ProductId);
        Assert.Equal(0.50m, costed.Cost);
        // Products with no price at the store aren't compared at all, so they aren't listed.
        Assert.Equal(
            [
                new SkippedProduct("by-weight", ConversionGaps.Density),
                new SkippedProduct("by-count", ConversionGaps.ItemWeight),
            ],
            costed.SkippedProducts);
    }

    [Fact]
    public void Rejects_refuse_of_100_percent_or_more()
    {
        var line = new RecipeLineInput("line1", "onion", 1m, Units.Cup, 0.5m, [], [], RefusePercent: 100m);

        Assert.Throws<ArgumentOutOfRangeException>(() => Calculator.CalculateRecipeCost([line], 1, Units.All));
    }
}

public sealed class ConversionCheckTests
{
    private static readonly PricingCalculator Calculator = new();

    private static ConversionCheckRequest Request(
        decimal? density,
        IReadOnlyList<UnitConversion> conversions,
        params (UnitDefinition From, UnitDefinition To)[] pairs) =>
        new(
            "i1",
            Units.All,
            pairs.Select(pair => new ConversionPair(pair.From.UnitId, pair.To.UnitId)).ToArray(),
            density,
            conversions);

    [Fact]
    public void Reports_each_pair_with_the_same_rules_as_costing()
    {
        var results = Calculator.CheckConversions(Request(
            density: null,
            conversions: [new UnitConversion("i1", 3, 1, 150m)],
            (Units.Cup, Units.Pound),
            (Units.Cup, Units.Milliliter),
            (Units.Each, Units.Pound),
            (Units.Tablespoon, Units.Each)));

        Assert.Equal(
            [
                new ConversionCheckResult(12, 7, null, ConversionGaps.Density),
                new ConversionCheckResult(12, 2, ConversionRoutes.Standard, null),
                new ConversionCheckResult(3, 7, ConversionRoutes.IngredientConversion, null),
                // Each reaches grams through the conversion, but grams don't reach tablespoons.
                new ConversionCheckResult(10, 3, null, ConversionGaps.Density),
            ],
            results);
    }

    [Fact]
    public void Reports_density_routes_when_a_density_is_set()
    {
        var result = Assert.Single(Calculator.CheckConversions(Request(0.5m, [], (Units.Cup, Units.Pound))));

        Assert.Equal(ConversionRoutes.Density, result.Route);
        Assert.Null(result.Missing);
    }

    [Fact]
    public void Rejects_a_pair_with_a_unit_missing_from_the_list()
    {
        var request = Request(null, [], (Units.Cup, Units.Pound)) with { Pairs = [new ConversionPair(12, 99)] };

        Assert.Throws<ArgumentException>(() => Calculator.CheckConversions(request));
    }
}

/// <summary>The HTTP API binds requests with ASP.NET's web defaults, and the backend sends decimals as text.</summary>
public sealed class PricingRequestBindingTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Reads_units_and_refuse_from_a_cost_request()
    {
        const string json = """
            {
              "servings": 2,
              "units": [{ "unitId": 1, "unitType": "weight", "conversionToBase": "1.000000000" }],
              "lines": [
                {
                  "recipeIngredientId": "4001", "ingredientId": "5001", "quantity": "1.0000",
                  "unit": { "unitId": 12, "unitType": "volume", "conversionToBase": "236.588236500" },
                  "densityGramsPerMl": "0.676280000", "refusePercent": "10.00",
                  "candidates": [], "conversions": []
                },
                {
                  "recipeIngredientId": "4002", "ingredientId": "5002", "quantity": "2",
                  "unit": { "unitId": 1, "unitType": "weight", "conversionToBase": "1" },
                  "densityGramsPerMl": null, "candidates": [], "conversions": []
                }
              ]
            }
            """;

        var request = JsonSerializer.Deserialize<RecipeCostRequest>(json, Web)!;

        Assert.Equal(1, Assert.Single(request.Units!).UnitId);
        Assert.Equal(10m, request.Lines[0].RefusePercent);
        Assert.Equal(0.67628m, request.Lines[0].DensityGramsPerMl);
        // Older backends send no refuse.
        Assert.Equal(0m, request.Lines[1].RefusePercent);
    }

    [Fact]
    public void Reads_a_conversion_check_request()
    {
        const string json = """
            {
              "ingredientId": "5001",
              "units": [{ "unitId": 12, "unitType": "volume", "conversionToBase": "236.5882365" }],
              "pairs": [{ "fromUnitId": 12, "toUnitId": 12 }],
              "densityGramsPerMl": null,
              "refusePercent": "0",
              "conversions": [{ "ingredientId": "5001", "fromUnitId": 12, "toUnitId": 1, "conversionFactor": "200" }]
            }
            """;

        var request = JsonSerializer.Deserialize<ConversionCheckRequest>(json, Web)!;

        Assert.Equal(new ConversionPair(12, 12), Assert.Single(request.Pairs));
        Assert.Equal(200m, Assert.Single(request.Conversions).ConversionFactor);
        Assert.Null(request.DensityGramsPerMl);
    }
}
