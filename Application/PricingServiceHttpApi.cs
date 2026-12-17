using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RecipeCost.Pricing.Integrations;

namespace RecipeCost.Pricing.Application;

/// <summary>
/// The pricing service's HTTP endpoints. The backend is the only caller: every endpoint except
/// /healthz requires the shared PRICING_SERVICE_TOKEN as a bearer token.
/// </summary>
/// <remarks>
/// Every money and decimal value is sent as a string. A JSON number would be read as a double
/// on the other side and could lose precision.
/// </remarks>
public static class PricingServiceHttpApi
{
    public static void MapPricingServiceHttpApi(this WebApplication app)
    {
        // No token needed, so health checks can call it without credentials.
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

        // Calculate a recipe cost from everything the caller sends: the recipe lines with their candidate products and prices,
        // the number of servings, its conversions and density, and the unit list. Nothing is read from a database or store.
        app.MapPost("/v1/pricing/calculate", (
            HttpContext context,
            RecipeCostRequest request,
            IConfiguration configuration,
            PricingCalculator calculator) =>
        {
            var authorizationFailure = CheckAuthorization(context, configuration);
            if (authorizationFailure is not null) return authorizationFailure;

            try
            {
                var result = calculator.CalculateRecipeCost(request.Lines, request.Servings, request.Units);
                
                // Money is formatted to cents here. totalCost and costPerServing are null unless
                // every line has a cost (isComplete), so a partial sum is never shown as the total.
                // knownSubtotal adds up only the lines that have one.
                return Results.Ok(new
                {
                    knownSubtotal = PricingCalculator.FormatMoney(result.KnownSubtotal),
                    totalCost = result.TotalCost.HasValue
                        ? PricingCalculator.FormatMoney(result.TotalCost.Value)
                        : null,
                    costPerServing = result.CostPerServing.HasValue
                        ? PricingCalculator.FormatMoney(result.CostPerServing.Value)
                        : null,
                    currencyCode = result.CurrencyCode,
                    isComplete = result.IsComplete,
                    lines = result.Lines.Select(line => new
                    {
                        recipeIngredientId = line.RecipeIngredientId,
                        ingredientId = line.IngredientId,
                        productId = line.ProductId,
                        priceId = line.PriceId,
                        cost = line.Cost.HasValue ? PricingCalculator.FormatMoney(line.Cost.Value) : null,
                        currencyCode = line.CurrencyCode,
                        priceRecordedAt = line.PriceRecordedAt,
                        source = line.Source,
                        // Set only when the line has no cost; it says why.
                        issue = line.Issue,
                        // Priced products left out because their package unit doesn't convert
                        // from the line's unit, and what each one lacks.
                        skippedProducts = line.SkippedProducts.Select(product => new
                        {
                            productId = product.ProductId,
                            missing = product.Missing,
                        }),
                    }),
                });
            }
            // Malformed input, such as zero servings, a negative quantity or a price filed under the
            // wrong product. ArgumentOutOfRangeException is caught here too, since it derives from
            // ArgumentException.
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { message = error.Message });
            }
            // Well-formed input that still can't be priced, such as prices in more than one
            // currency, which can't be compared or added up.
            catch (InvalidOperationException error)
            {
                return Results.UnprocessableEntity(new { message = error.Message });
            }
        });

        // Which unit pairs convert for one ingredient, with no store or prices. The ingredient
        // page asks this so it applies the same rules as recipe costing.
        app.MapPost("/v1/pricing/conversion-check", (
            HttpContext context,
            ConversionCheckRequest request,
            IConfiguration configuration,
            PricingCalculator calculator) =>
        {
            var authorizationFailure = CheckAuthorization(context, configuration);
            if (authorizationFailure is not null) return authorizationFailure;

            try
            {
                var pairs = calculator.CheckConversions(request);
                return Results.Ok(new
                {
                    pairs = pairs.Select(pair => new
                    {
                        fromUnitId = pair.FromUnitId,
                        toUnitId = pair.ToUnitId,
                        route = pair.Route,
                        missing = pair.Missing,
                    }),
                });
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { message = error.Message });
            }
        });

        // Search USDA FoodData Central. The ingredient density page uses it to find the food whose
        // portion data gives the ingredient's density (see density-suggestions below).
        app.MapPost("/v1/usda/foods/search", async (
            HttpContext context,
            SearchUsdaFoodsHttpRequest request,
            IConfiguration configuration,
            UsdaFoodDataClient usdaClient,
            CancellationToken cancellationToken) =>
        {
            var authorizationFailure = CheckAuthorization(context, configuration);
            if (authorizationFailure is not null) return authorizationFailure;

            try
            {
                var foods = await usdaClient.SearchFoodsAsync(request.Query, cancellationToken);
                return Results.Ok(new { foods });
            }
            // The trimmed query is shorter than 2 or longer than 200 characters.
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { message = error.Message });
            }
            // The client picks the status code: 503 when the USDA API key isn't configured or USDA
            // is down, slow or rate limiting, and 502 when USDA sends back an error or a bad response.
            catch (UsdaFoodDataException error)
            {
                return Results.Json(new { message = error.Message }, statusCode: error.StatusCode);
            }
        });

        // Densities (grams per mL) for one USDA food, one per volume portion such as "1 cup", from
        // that portion's gram weight. Each comes with USDA's refuse percent for the food. The user
        // picks one so volume units can convert to weight. The :int constraint returns 404 for an
        // ID that isn't a number before this handler runs.
        app.MapGet("/v1/usda/foods/{fdcId:int}/density-suggestions", async (
            HttpContext context,
            int fdcId,
            IConfiguration configuration,
            UsdaFoodDataClient usdaClient,
            CancellationToken cancellationToken) =>
        {
            var authorizationFailure = CheckAuthorization(context, configuration);
            if (authorizationFailure is not null) return authorizationFailure;

            try
            {
                var suggestions = await usdaClient.GetDensitySuggestionsAsync(fdcId, cancellationToken);
                return Results.Ok(new
                {
                    suggestions = suggestions.Select(item => new
                    {
                        item.FdcId,
                        item.DataType,
                        item.FoodDescription,
                        item.PortionId,
                        portionAmount = FormatDecimal(item.PortionAmount),
                        item.PortionDescription,
                        item.MeasureUnit,
                        gramWeight = FormatDecimal(item.GramWeight),
                        densityGramsPerMl = FormatDecimal(item.DensityGramsPerMl),
                        item.NdbNumber,
                        refusePercent = FormatDecimal(item.RefusePercent),
                        item.RefuseDescription,
                    }),
                });
            }
            // fdcId is zero or negative.
            catch (ArgumentOutOfRangeException error)
            {
                return Results.BadRequest(new { message = error.Message });
            }
            // As in search, the client picks the status code (503 or 502).
            catch (UsdaFoodDataException error)
            {
                return Results.Json(new { message = error.Message }, statusCode: error.StatusCode);
            }
        });
    }

    /// <summary>
    /// Checks the bearer token against PRICING_SERVICE_TOKEN. Returns null when the caller may
    /// continue, or else the error response to send.
    /// </summary>
    private static IResult? CheckAuthorization(HttpContext context, IConfiguration configuration)
    {
        var expected = configuration["PRICING_SERVICE_TOKEN"];
        // With no token configured, return 503 rather than letting every request through, and
        // rather than 401, which would blame the caller for the service's own misconfiguration.
        if (string.IsNullOrWhiteSpace(expected))
        {
            return Results.Problem(
                "Pricing service credentials are not configured.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // A missing header or one with another scheme becomes an empty token, which never matches.
        var authorization = context.Request.Headers.Authorization.ToString();
        var supplied = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            ? authorization["Bearer ".Length..]
            : string.Empty;
        var actualBytes = Encoding.UTF8.GetBytes(supplied);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        // Compare in constant time, so how long a rejection takes doesn't reveal how many leading
        // characters of a guess were right.
        return actualBytes.Length == expectedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes)
            ? null
            : Results.Unauthorized();
    }

    // Full precision with no trailing zeros, sent as a string so JSON numbers don't round it.
    private static string FormatDecimal(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>Body of POST /v1/pricing/calculate.</summary>
/// <param name="Lines">One entry per recipe ingredient, each with its candidate products and prices.</param>
/// <param name="Servings">Divides the total into the cost per serving. Must be greater than zero.</param>
/// <param name="Units">Every unit, so conversions can chain through units no line or package uses.</param>
public sealed record RecipeCostRequest(
    IReadOnlyList<RecipeLineInput> Lines,
    int Servings,
    IReadOnlyList<UnitDefinition>? Units = null);

/// <summary>Body of POST /v1/usda/foods/search.</summary>
/// <param name="Query">The search text, 2 to 200 characters.</param>
public sealed record SearchUsdaFoodsHttpRequest(string Query);
