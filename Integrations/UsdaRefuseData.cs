using System.Globalization;
using System.Text.Json;

namespace RecipeCost.Pricing.Integrations;

/// <summary>The share of a food as bought that isn't eaten, and what that part is.</summary>
public sealed record UsdaRefuse(decimal Percent, string Description);

/// <summary>
/// USDA refuse percentages by NDB number, bundled with the service. Built by
/// scripts/build_usda_refuse_data.py from SR28, which FoodData Central's SR Legacy foods
/// still point to through their ndbNumber. Only foods with refuse above 0 are listed.
/// </summary>
public sealed class UsdaRefuseData(IReadOnlyDictionary<int, UsdaRefuse> foods)
{
    private const string ResourceName = "UsdaRefuseData.json";

    public static UsdaRefuseData Empty { get; } = new(new Dictionary<int, UsdaRefuse>());

    public int Count => foods.Count;

    /// <summary>The food's refuse, or null when USDA lists none.</summary>
    public UsdaRefuse? Find(int ndbNumber) => foods.TryGetValue(ndbNumber, out var refuse) ? refuse : null;

    public static UsdaRefuseData LoadBundled()
    {
        using var stream = typeof(UsdaRefuseData).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The {ResourceName} resource is missing from the build.");
        using var document = JsonDocument.Parse(stream);
        var foods = new Dictionary<int, UsdaRefuse>();
        foreach (var food in document.RootElement.GetProperty("foods").EnumerateObject())
        {
            var values = food.Value;
            foods[int.Parse(food.Name, NumberStyles.None, CultureInfo.InvariantCulture)] = new UsdaRefuse(
                values[0].GetDecimal(),
                values[1].GetString() ?? string.Empty);
        }
        return new UsdaRefuseData(foods);
    }
}
