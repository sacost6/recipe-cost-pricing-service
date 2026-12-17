using System.Text.Json;
using RecipeCost.Pricing.Integrations;

namespace RecipeCost.Pricing.Tests;

/// <summary>Volume portions read from saved USDA food details. Fixtures/Usda/README.md lists the expectations.</summary>
public sealed class UsdaDensitySuggestionTests
{
    [Theory]
    [InlineData(168894, 1)] // SR Legacy flour: cup
    [InlineData(789890, 0)] // Foundation flour: only a serving size
    [InlineData(171265, 4)] // SR Legacy milk: fl oz, cup, tbsp, quart
    [InlineData(746782, 1)] // Foundation milk: cup
    [InlineData(2705385, 2)] // FNDDS milk: cup, fl oz
    [InlineData(170000, 3)] // SR Legacy onion: cup chopped, cup sliced, tbsp chopped
    [InlineData(790646, 0)] // Foundation onion: one whole onion, not a volume
    [InlineData(2709795, 1)] // FNDDS onion: cup
    [InlineData(173410, 2)] // SR Legacy butter: cup, tbsp
    [InlineData(790508, 0)] // Foundation butter: no portions
    [InlineData(2710155, 2)] // FNDDS butter: cup, tablespoon
    [InlineData(168833, 5)] // SR Legacy brown sugar: packed and unpacked cups and teaspoons
    [InlineData(2710260, 2)] // FNDDS brown sugar: cup, teaspoon
    public async Task Reads_every_volume_portion_in_each_dataset(int fdcId, int expectedCount)
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var suggestions = await client.GetDensitySuggestionsAsync(fdcId);

        Assert.Equal(expectedCount, suggestions.Count);
    }

    [Fact]
    public async Task Reads_the_sr_legacy_cup_of_flour_from_the_modifier()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var cup = Assert.Single(await client.GetDensitySuggestionsAsync(168894));

        Assert.Equal(83944, cup.PortionId);
        Assert.Equal(1m, cup.PortionAmount);
        Assert.Equal("1 cup", cup.PortionDescription);
        Assert.Equal("cup", cup.MeasureUnit);
        Assert.Equal(125m, cup.GramWeight);
        Assert.Equal(0.528344m, decimal.Round(cup.DensityGramsPerMl, 6));
        Assert.Equal("SR Legacy", cup.DataType);
    }

    [Fact]
    public async Task Labels_sr_legacy_portions_so_packed_and_unpacked_can_be_told_apart()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var portions = (await client.GetDensitySuggestionsAsync(168833))
            .ToDictionary(item => item.PortionDescription, item => item.GramWeight);

        Assert.Equal(220m, portions["1 cup packed"]);
        Assert.Equal(145m, portions["1 cup unpacked"]);
        Assert.Equal(4.6m, portions["1 tsp packed"]);
    }

    [Fact]
    public async Task Keeps_the_preparation_in_sr_legacy_labels()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var labels = (await client.GetDensitySuggestionsAsync(170000)).Select(item => item.PortionDescription);

        Assert.Equal(["1 cup, chopped", "1 cup, sliced", "1 tbsp chopped"], labels);
    }

    [Fact]
    public async Task Reads_fndds_quantities_from_the_description_and_skips_guideline_amounts()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var milk = await client.GetDensitySuggestionsAsync(2705385);

        Assert.Equal(["1 cup", "1 fl oz"], milk.Select(item => item.PortionDescription));
        Assert.Equal([244m, 30.5m], milk.Select(item => item.GramWeight));
        Assert.Equal(["cup", "fl oz"], milk.Select(item => item.MeasureUnit));
        Assert.DoesNotContain(milk, item => item.PortionDescription.StartsWith("Guideline", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reads_fndds_tablespoons()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var butter = await client.GetDensitySuggestionsAsync(2710155);

        var tablespoon = Assert.Single(butter, item => item.MeasureUnit == "tbsp");
        Assert.Equal("1 tablespoon", tablespoon.PortionDescription);
        Assert.Equal(14m, tablespoon.GramWeight);
    }

    [Fact]
    public async Task Still_reads_foundation_portions_with_a_real_measure_unit()
    {
        var client = UsdaFixtures.CreateClient(UsdaFixtures.FoodDetails());

        var cup = Assert.Single(await client.GetDensitySuggestionsAsync(746782));

        Assert.Equal("1 cup", cup.PortionDescription);
        Assert.Equal(249m, cup.GramWeight);
    }
}

public sealed class UsdaPortionParserTests
{
    [Theory]
    [InlineData("1 cup", 1, "cup")]
    [InlineData("1 cup, NFS", 1, "cup")]
    [InlineData("1/4 cup", 0.25, "cup")]
    [InlineData("1 1/2 cups", 1.5, "cup")]
    [InlineData("0.5 cup, diced", 0.5, "cup")]
    [InlineData("2 tablespoons", 2, "tbsp")]
    [InlineData("1 teaspoon, NFS", 1, "tsp")]
    [InlineData("1 fl oz", 1, "fl oz")]
    [InlineData("1 quart", 1, "quart")]
    public void Reads_a_leading_quantity_and_measure(string text, double quantity, string unit)
    {
        Assert.True(UsdaPortionParser.TryParseQuantityAndMeasure(text, out var parsed, out var measure));
        Assert.Equal((decimal)quantity, parsed);
        Assert.Equal(unit, measure.Unit);
    }

    [Theory]
    [InlineData("Guideline amount per fl oz of beverage")]
    [InlineData("Guideline amount per cup of hot cereal")]
    [InlineData("Quantity not specified")]
    [InlineData("1 individual school container")]
    [InlineData("1 cubic inch")]
    [InlineData("1 large or thick slice")]
    [InlineData("1/0 cup")]
    [InlineData("")]
    public void Rejects_text_that_does_not_start_with_a_volume(string text)
    {
        Assert.False(UsdaPortionParser.TryParseQuantityAndMeasure(text, out _, out _));
    }

    [Fact]
    public void Includes_a_fractional_sr_legacy_amount_in_the_label()
    {
        using var portion = JsonDocument.Parse(
            """{ "id": 1, "amount": 0.5, "modifier": "cup, diced", "gramWeight": 75, "measureUnit": { "name": "undetermined", "abbreviation": "undetermined" } }""");

        Assert.True(UsdaPortionParser.TryRead(portion.RootElement, out var volume));
        Assert.Equal(0.5m, volume.Amount);
        Assert.Equal("0.5 cup, diced", volume.Label);
    }

    [Fact]
    public void Ignores_numeric_fndds_modifiers()
    {
        // FNDDS stores a code in the modifier and the measure in the description.
        using var portion = JsonDocument.Parse(
            """{ "id": 1, "modifier": "10205", "portionDescription": "Quantity not specified", "gramWeight": 28, "measureUnit": { "name": "undetermined" } }""");

        Assert.False(UsdaPortionParser.TryRead(portion.RootElement, out _));
    }
}
