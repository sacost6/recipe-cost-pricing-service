using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RecipeCost.Pricing.Integrations;

/// <summary>A USDA portion that measures a volume, read from any of the supported datasets.</summary>
/// <param name="Amount">How many of <paramref name="Unit"/> the portion holds.</param>
/// <param name="Unit">The volume unit, such as "cup" or "tbsp".</param>
/// <param name="MillilitersPerUnit">Milliliters in one <paramref name="Unit"/>.</param>
/// <param name="Label">What to show the user, such as "1 cup, chopped".</param>
internal readonly record struct UsdaVolumePortion(decimal Amount, string Unit, decimal MillilitersPerUnit, string Label);

/// <summary>
/// Reads volume portions from USDA FoodData Central. Each dataset stores them differently:
/// Foundation uses a real measure unit ("cup"); SR Legacy sets the unit to "undetermined"
/// and puts the measure in the modifier ("cup, chopped"); FNDDS has no amount and puts the
/// quantity and measure in the description ("1 cup, NFS").
/// </summary>
internal static partial class UsdaPortionParser
{
    private static readonly (string Name, decimal Milliliters, string Unit)[] VolumeMeasures =
    [
        ("milliliter", 1m, "mL"), ("millilitre", 1m, "mL"), ("ml", 1m, "mL"),
        ("milliliters", 1m, "mL"), ("millilitres", 1m, "mL"),
        ("liter", 1000m, "L"), ("liters", 1000m, "L"), ("litre", 1000m, "L"), ("litres", 1000m, "L"), ("l", 1000m, "L"),
        ("teaspoon", 4.928921594m, "tsp"), ("teaspoons", 4.928921594m, "tsp"), ("tsp", 4.928921594m, "tsp"),
        ("tablespoon", 14.786764781m, "tbsp"), ("tablespoons", 14.786764781m, "tbsp"),
        ("tbsp", 14.786764781m, "tbsp"), ("tbs", 14.786764781m, "tbsp"),
        ("fluid ounce", 29.573529563m, "fl oz"), ("fluid ounces", 29.573529563m, "fl oz"), ("fl oz", 29.573529563m, "fl oz"),
        ("cup", 236.588236500m, "cup"), ("cups", 236.588236500m, "cup"),
        ("pint", 473.176473m, "pint"), ("pints", 473.176473m, "pint"), ("pt", 473.176473m, "pint"),
        ("quart", 946.352946m, "quart"), ("quarts", 946.352946m, "quart"), ("qt", 946.352946m, "quart"),
        ("gallon", 3785.411784m, "gallon"), ("gallons", 3785.411784m, "gallon"), ("gal", 3785.411784m, "gallon"),
    ];

    /// <summary>Reads a portion from a food details response, or returns false if it isn't a volume.</summary>
    public static bool TryRead(JsonElement portion, out UsdaVolumePortion volume)
    {
        var amount = ReadDecimal(portion, "amount");
        var description = (ReadString(portion, "portionDescription") ?? string.Empty).Trim();
        var modifier = (ReadString(portion, "modifier") ?? string.Empty).Trim();
        string? unitName = null;
        string? unitAbbreviation = null;
        if (portion.TryGetProperty("measureUnit", out var unit) && unit.ValueKind == JsonValueKind.Object)
        {
            unitName = ReadString(unit, "name");
            unitAbbreviation = ReadString(unit, "abbreviation");
        }

        // Foundation: the portion has a real volume unit.
        if (amount > 0 &&
            (TryMatchMeasure(unitAbbreviation, out var measure) || TryMatchMeasure(unitName, out measure)))
        {
            var label = description.Length > 0
                ? description
                : $"{FormatAmount(amount)} {unitName ?? measure.Unit}{(modifier.Length > 0 ? $", {modifier}" : string.Empty)}";
            volume = new UsdaVolumePortion(amount, measure.Unit, measure.Milliliters, label);
            return true;
        }

        // SR Legacy: the unit is "undetermined" and the modifier starts with the measure.
        if (amount > 0 && TryMatchMeasure(modifier, out measure))
        {
            volume = new UsdaVolumePortion(amount, measure.Unit, measure.Milliliters, $"{FormatAmount(amount)} {modifier}");
            return true;
        }

        // FNDDS: no amount; the description starts with a quantity and a measure.
        if (TryParseQuantityAndMeasure(description, out var quantity, out measure))
        {
            volume = new UsdaVolumePortion(quantity, measure.Unit, measure.Milliliters, description);
            return true;
        }

        volume = default;
        return false;
    }

    /// <summary>
    /// Reads text that starts with a quantity and a volume measure, such as "1 cup, NFS",
    /// "1/4 cup" or "1 1/2 cups". Text that only mentions a measure later on, such as
    /// "Guideline amount per fl oz of beverage", doesn't count.
    /// </summary>
    public static bool TryParseQuantityAndMeasure(
        string? text,
        out decimal quantity,
        out (string Unit, decimal Milliliters) measure)
    {
        quantity = 0;
        measure = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = LeadingQuantity().Match(text);
        if (!match.Success || !TryMatchMeasure(match.Groups["rest"].Value, out measure))
        {
            return false;
        }

        if (match.Groups["whole"].Success)
        {
            quantity = decimal.Parse(match.Groups["whole"].Value, CultureInfo.InvariantCulture);
        }

        if (match.Groups["numerator"].Success)
        {
            var denominator = decimal.Parse(match.Groups["denominator"].Value, CultureInfo.InvariantCulture);
            if (denominator == 0)
            {
                return false;
            }

            quantity += decimal.Parse(match.Groups["numerator"].Value, CultureInfo.InvariantCulture) / denominator;
        }
        else if (match.Groups["decimal"].Success)
        {
            quantity = decimal.Parse(match.Groups["decimal"].Value, CultureInfo.InvariantCulture);
        }

        return quantity > 0;
    }

    /// <summary>True when the text is a volume measure or starts with one ("cup, chopped").</summary>
    public static bool TryMatchMeasure(string? value, out (string Unit, decimal Milliliters) measure)
    {
        measure = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = NonWord().Replace(value.Trim().ToLowerInvariant(), " ").Trim();
        foreach (var candidate in VolumeMeasures)
        {
            if (normalized == candidate.Name || normalized.StartsWith(candidate.Name + " ", StringComparison.Ordinal))
            {
                measure = (candidate.Unit, candidate.Milliliters);
                return true;
            }
        }

        return false;
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("0.###", CultureInfo.InvariantCulture);

    private static string? ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static decimal ReadDecimal(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return 0;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetDecimal(out var value))
        {
            return value;
        }

        return property.ValueKind == JsonValueKind.String &&
               decimal.TryParse(property.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value)
            ? value
            : 0;
    }

    // "1 1/2 cups", "1/4 cup", "0.5 cup", "1 cup": a mixed number, a fraction, or a number, then the rest.
    [GeneratedRegex(
        @"^\s*(?:(?<whole>\d+)\s+(?<numerator>\d+)/(?<denominator>\d+)|(?<numerator>\d+)/(?<denominator>\d+)|(?<decimal>\d*\.\d+|\d+))\s+(?<rest>\S.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex LeadingQuantity();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWord();
}
