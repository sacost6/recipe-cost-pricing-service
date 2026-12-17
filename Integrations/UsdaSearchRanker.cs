using System.Text.Json;
using System.Text.RegularExpressions;

namespace RecipeCost.Pricing.Integrations;

/// <summary>A USDA search result with the fields ranking reads.</summary>
public sealed record UsdaSearchCandidate(
    int FdcId,
    string DataType,
    string Description,
    string? BrandOwner,
    string? FoodCategory,
    IReadOnlyList<string> MeasureTexts);

/// <summary>A reviewed shared-default food: searches that match <paramref name="Name"/> list it first.</summary>
public sealed record UsdaStapleFood(string Name, int FdcId, string DataType, string Description);

/// <summary>
/// Data bundled with the service for ranking USDA searches. Built by
/// scripts/build_usda_search_data.py from the USDA SR Legacy download and
/// backend/data/ingredient_defaults/densities.csv.
/// </summary>
public sealed class UsdaSearchData(IReadOnlySet<int> srLegacyFoodsWithVolumePortions, IReadOnlyList<UsdaStapleFood> staples)
{
    private const string ResourceName = "UsdaSearchData.json";

    public IReadOnlySet<int> SrLegacyFoodsWithVolumePortions { get; } = srLegacyFoodsWithVolumePortions;
    public IReadOnlyList<UsdaStapleFood> Staples { get; } = staples;

    public static UsdaSearchData Empty { get; } = new(new HashSet<int>(), []);

    public static UsdaSearchData LoadBundled()
    {
        using var stream = typeof(UsdaSearchData).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The {ResourceName} resource is missing from the build.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var volumeFoods = root.GetProperty("srLegacyFoodsWithVolumePortions")
            .EnumerateArray()
            .Select(item => item.GetInt32())
            .ToHashSet();
        var staples = root.GetProperty("staples")
            .EnumerateArray()
            .Select(item => new UsdaStapleFood(
                item.GetProperty("name").GetString()!,
                item.GetProperty("fdcId").GetInt32(),
                item.GetProperty("dataType").GetString()!,
                item.GetProperty("description").GetString()!))
            .ToArray();
        return new UsdaSearchData(volumeFoods, staples);
    }
}

/// <summary>
/// Orders USDA search results so the food a cook means comes first. USDA's own order is
/// by text relevance, which puts "Arrowroot flour" ahead of all-purpose flour and doesn't
/// return plain long-grain rice for "rice" at all.
/// </summary>
public static partial class UsdaSearchRanker
{
    private static readonly HashSet<string> PreparedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Fast Foods", "Restaurant Foods", "Baby Foods", "Snacks", "Meals, Entrees, and Side Dishes",
    };

    private static readonly HashSet<string> CookedWords = new(StringComparer.Ordinal)
    {
        "cooked", "fried", "boiled", "baked", "roasted", "sauteed", "steamed", "stewed", "braised", "grilled",
        "toasted", "prepared", "reconstituted", "microwaved", "broiled", "scrambled", "poached",
    };

    // Capitalized words that are USDA wording, not brand names.
    private static readonly HashSet<string> NotBrands = new(StringComparer.Ordinal) { "NFS", "USDA", "WIC" };

    /// <summary>
    /// Ranks results, best first:
    /// 1. Staples whose name matches the query, closest name first. A matching staple USDA
    ///    didn't return is added.
    /// 2. Results whose description has every query word.
    /// 3. Generic foods before brand-name, restaurant and other prepared foods.
    /// 4. Foods as bought before cooked forms, unless the query names the cooking.
    /// 5. Foods with a volume portion, which is what density needs.
    /// 6. Fewer extra words before the description covers the query.
    /// 7. SR Legacy, which has the most volume portions, then USDA's own order.
    /// </summary>
    public static IReadOnlyList<UsdaSearchCandidate> Rank(
        string query,
        IReadOnlyList<UsdaSearchCandidate> results,
        UsdaSearchData data)
    {
        var queryWords = Words(query);
        var querySet = queryWords.ToHashSet(StringComparer.Ordinal);
        var candidates = results.ToList();

        var stapleRanks = new Dictionary<int, int>();
        for (var index = 0; index < data.Staples.Count; index++)
        {
            var staple = data.Staples[index];
            var nameSet = Words(staple.Name).ToHashSet(StringComparer.Ordinal);
            if (querySet.Count == 0 || !(querySet.IsSubsetOf(nameSet) || nameSet.IsSubsetOf(querySet)))
            {
                continue;
            }

            // Closer names first, then the order of the defaults file.
            var difference = nameSet.Count + querySet.Count - 2 * nameSet.Intersect(querySet).Count();
            var rank = difference * 1000 + index;
            if (!stapleRanks.TryGetValue(staple.FdcId, out var existing) || rank < existing)
            {
                stapleRanks[staple.FdcId] = rank;
            }

            if (candidates.All(candidate => candidate.FdcId != staple.FdcId))
            {
                candidates.Add(new UsdaSearchCandidate(staple.FdcId, staple.DataType, staple.Description, null, null, []));
            }
        }

        return candidates
            .Select((candidate, index) => (Candidate: candidate, Index: index, Features: Describe(candidate, queryWords, querySet, data)))
            .OrderBy(item => stapleRanks.GetValueOrDefault(item.Candidate.FdcId, int.MaxValue))
            .ThenBy(item => !item.Features.HasAllWords)
            .ThenBy(item => item.Features.IsBrandOrPrepared)
            .ThenBy(item => item.Features.IsCooked)
            .ThenBy(item => !item.Features.HasVolumePortion)
            .ThenBy(item => item.Features.ExtraWords)
            .ThenBy(item => item.Candidate.DataType != "SR Legacy")
            .ThenBy(item => item.Index)
            .Select(item => item.Candidate)
            .ToArray();
    }

    private readonly record struct Features(
        bool HasAllWords,
        bool IsBrandOrPrepared,
        bool IsCooked,
        bool HasVolumePortion,
        int ExtraWords);

    private static Features Describe(
        UsdaSearchCandidate candidate,
        IReadOnlyList<string> queryWords,
        HashSet<string> querySet,
        UsdaSearchData data)
    {
        var words = Words(candidate.Description);
        var wordSet = words.ToHashSet(StringComparer.Ordinal);
        var hasAllWords = querySet.Count > 0 && querySet.IsSubsetOf(wordSet);

        // Words that aren't in the query, counted until every query word has appeared.
        var extraWords = int.MaxValue;
        if (hasAllWords)
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            extraWords = 0;
            foreach (var word in words)
            {
                if (querySet.Contains(word))
                {
                    covered.Add(word);
                }
                else
                {
                    extraWords++;
                }

                if (covered.Count == querySet.Count)
                {
                    break;
                }
            }
        }

        var isBrand = !string.IsNullOrWhiteSpace(candidate.BrandOwner) ||
                      CapitalizedWord().Matches(candidate.Description).Any(match => !NotBrands.Contains(match.Value));
        var isPrepared = candidate.FoodCategory is not null && PreparedCategories.Contains(candidate.FoodCategory);
        var isCooked = wordSet.Any(word => CookedWords.Contains(word) && !querySet.Contains(word));
        var hasVolumePortion = candidate.DataType switch
        {
            "SR Legacy" => data.SrLegacyFoodsWithVolumePortions.Contains(candidate.FdcId),
            _ => candidate.MeasureTexts.Any(text => UsdaPortionParser.TryParseQuantityAndMeasure(text, out _, out _)),
        };

        return new Features(hasAllWords, isBrand || isPrepared, isCooked, hasVolumePortion, extraWords);
    }

    /// <summary>Lowercase words with simple plural endings removed, so "Onions" matches "onion".</summary>
    internal static IReadOnlyList<string> Words(string text) =>
        WordPattern().Matches(text.ToLowerInvariant()).Select(match => Stem(match.Value)).ToArray();

    private static string Stem(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 3 && word.EndsWith("es", StringComparison.Ordinal) && "sxz".Contains(word[^3]))
        {
            return word[..^2];
        }

        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            return word[..^1];
        }

        return word;
    }

    [GeneratedRegex("[a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordPattern();

    // Brand names are capitalized in USDA descriptions: "QUAKER", "KELLOGG'S", "McDONALD'S".
    [GeneratedRegex("[A-Z]{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex CapitalizedWord();
}
