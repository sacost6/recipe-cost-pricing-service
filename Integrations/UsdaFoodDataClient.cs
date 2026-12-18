using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace RecipeCost.Pricing.Integrations;

public sealed record UsdaFoodSearchResult(
    int FdcId,
    string DataType,
    string Description,
    string? BrandOwner);

/// <param name="DensityGramsPerMl">Edible grams per millilitre.</param>
/// <param name="NdbNumber">The food's SR28 number, which links it to USDA's refuse data. FNDDS foods have none.</param>
/// <param name="RefusePercent">
/// The share of the food as bought that isn't eaten, from SR28. 0 when USDA lists none.
/// </param>
/// <param name="RefuseDescription">What the refuse is ("Stem ends, sprouts and defects"), when there is some.</param>
public sealed record UsdaDensitySuggestion(
    int FdcId,
    string DataType,
    string FoodDescription,
    int PortionId,
    decimal PortionAmount,
    string PortionDescription,
    string MeasureUnit,
    decimal GramWeight,
    decimal DensityGramsPerMl,
    int? NdbNumber,
    decimal RefusePercent,
    string? RefuseDescription);

public sealed class UsdaFoodDataException(int statusCode, string stage, string message)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Stage { get; } = stage;
}

public sealed class UsdaFoodDataClient(
    HttpClient httpClient,
    IConfiguration configuration,
    IMemoryCache cache,
    UsdaSearchData searchData,
    UsdaRefuseData refuseData)
{
    private static readonly string[] SupportedDataTypes =
    [
        "Foundation",
        "SR Legacy",
        "Survey (FNDDS)",
    ];

    // USDA ranks by text alone, so staples can sit far down its list: all-purpose flour is
    // 107th for "flour". Ask for a wide page (still one call), rank it here, and return the top.
    private const int SearchPageSize = 200;
    private const int SearchResultLimit = 25;

    private readonly string? _apiKey = configuration["USDA_FDC_API_KEY"];

    public async Task<IReadOnlyList<UsdaFoodSearchResult>> SearchFoodsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        var normalizedQuery = query.Trim();
        if (normalizedQuery.Length is < 2 or > 200)
        {
            throw new ArgumentException("Search query must contain 2 to 200 characters.", nameof(query));
        }

        var cacheKey = $"usda-food-search:{normalizedQuery.ToLowerInvariant()}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<UsdaFoodSearchResult>? cached) && cached is not null)
        {
            return cached;
        }

        var uri = $"foods/search?api_key={Uri.EscapeDataString(_apiKey!)}";
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(new
            {
                query = normalizedQuery,
                dataType = SupportedDataTypes,
                pageSize = SearchPageSize,
            }),
        };

        using var response = await SendAsync(request, "food search", cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);

        if (!document.RootElement.TryGetProperty("foods", out var foods) || foods.ValueKind != JsonValueKind.Array)
        {
            throw new UsdaFoodDataException(502, "food search", "USDA returned an invalid search response.");
        }

        var candidates = foods.EnumerateArray()
            .Select(food => new UsdaSearchCandidate(
                GetInt32(food, "fdcId"),
                GetString(food, "dataType") ?? string.Empty,
                GetString(food, "description") ?? string.Empty,
                GetString(food, "brandOwner"),
                GetFoodCategory(food),
                GetMeasureTexts(food)))
            .Where(food => food.FdcId > 0 && food.Description.Length > 0)
            .ToArray();

        var results = UsdaSearchRanker.Rank(normalizedQuery, candidates, searchData)
            .Take(SearchResultLimit)
            .Select(food => new UsdaFoodSearchResult(food.FdcId, food.DataType, food.Description, food.BrandOwner))
            .ToArray();

        cache.Set(cacheKey, results, TimeSpan.FromMinutes(30));
        return results;
    }

    public async Task<IReadOnlyList<UsdaDensitySuggestion>> GetDensitySuggestionsAsync(
        int fdcId,
        CancellationToken cancellationToken = default)
    {
        EnsureConfigured();
        if (fdcId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(fdcId));
        }

        var cacheKey = $"usda-density-suggestions:{fdcId}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<UsdaDensitySuggestion>? cached) && cached is not null)
        {
            return cached;
        }

        var uri = $"food/{fdcId}?format=full&api_key={Uri.EscapeDataString(_apiKey!)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendAsync(request, "food details", cancellationToken);
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);

        var root = document.RootElement;
        var dataType = GetString(root, "dataType") ?? string.Empty;
        var description = GetString(root, "description") ?? string.Empty;
        var ndbNumber = GetNdbNumber(root);
        var refuse = ndbNumber is { } number ? refuseData.Find(number) : null;
        var suggestions = new List<UsdaDensitySuggestion>();

        if (root.TryGetProperty("foodPortions", out var portions) && portions.ValueKind == JsonValueKind.Array)
        {
            foreach (var portion in portions.EnumerateArray())
            {
                var portionId = GetInt32(portion, "id");
                var gramWeight = GetDecimal(portion, "gramWeight");
                if (portionId <= 0 || gramWeight <= 0 || !UsdaPortionParser.TryRead(portion, out var volume))
                {
                    continue;
                }

                suggestions.Add(new UsdaDensitySuggestion(
                    fdcId,
                    dataType,
                    description,
                    portionId,
                    volume.Amount,
                    volume.Label,
                    volume.Unit,
                    gramWeight,
                    gramWeight / (volume.Amount * volume.MillilitersPerUnit),
                    ndbNumber,
                    refuse?.Percent ?? 0m,
                    refuse?.Description));
            }
        }

        var result = suggestions
            .OrderBy(item => item.PortionDescription, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        cache.Set(cacheKey, result, TimeSpan.FromHours(12));
        return result;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        string stage,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return response;
            }

            var statusCode = response.StatusCode == HttpStatusCode.TooManyRequests
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status502BadGateway;
            response.Dispose();
            throw new UsdaFoodDataException(statusCode, stage, "USDA FoodData Central request failed.");
        }
        catch (UsdaFoodDataException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UsdaFoodDataException(StatusCodes.Status503ServiceUnavailable, stage, "USDA request timed out.");
        }
        catch (HttpRequestException)
        {
            throw new UsdaFoodDataException(StatusCodes.Status503ServiceUnavailable, stage, "USDA is unavailable right now.");
        }
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new UsdaFoodDataException(
                StatusCodes.Status503ServiceUnavailable,
                "configuration",
                "USDA FoodData Central credentials are not configured.");
        }
    }

    // Search results give the category as text. Food details use an object, so accept both.
    private static string? GetFoodCategory(JsonElement food)
    {
        if (!food.TryGetProperty("foodCategory", out var category))
        {
            return null;
        }

        return category.ValueKind switch
        {
            JsonValueKind.String => category.GetString(),
            JsonValueKind.Object => GetString(category, "description"),
            _ => null,
        };
    }

    // Search results list portions only for FNDDS foods, as "1 cup" style text.
    private static IReadOnlyList<string> GetMeasureTexts(JsonElement food)
    {
        if (!food.TryGetProperty("foodMeasures", out var measures) || measures.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return measures.EnumerateArray()
            .Select(measure => GetString(measure, "disseminationText"))
            .OfType<string>()
            .ToArray();
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int GetInt32(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) && property.TryGetInt32(out var value)
            ? value
            : 0;

    /// <summary>SR Legacy foods give ndbNumber as a number (flour is 20081). Accept text too.</summary>
    private static int? GetNdbNumber(JsonElement food)
    {
        if (!food.TryGetProperty("ndbNumber", out var property))
        {
            return null;
        }

        var number = property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(
                property.GetString(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var value) => value,
            _ => 0,
        };
        return number > 0 ? number : null;
    }

    private static decimal GetDecimal(JsonElement element, string propertyName)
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
}
