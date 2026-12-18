using System.Globalization;

namespace RecipeCost.Pricing.Application;

public sealed class PricingCalculator
{
    /// <param name="units">
    /// Every unit, so conversions can chain through units that no line or package uses, such as
    /// grams between a cup-to-gram conversion and a package sold in pounds. Line and package units
    /// are always included.
    /// </param>
    public RecipeCostResult CalculateRecipeCost(
        IEnumerable<RecipeLineInput> inputLines,
        int servings,
        IEnumerable<UnitDefinition>? units = null)
    {
        ArgumentNullException.ThrowIfNull(inputLines);
        if (servings <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(servings), "Servings must be greater than zero.");
        }

        // Build one unit graph for the whole recipe. The caller's unit list may leave out a line's
        // unit or a package's unit, so add those too. A unit already in the graph keeps its first
        // definition.
        var requestLines = inputLines.ToArray();
        var graph = new UnitGraph(units ?? []);
        foreach (var line in requestLines)
        {
            ArgumentNullException.ThrowIfNull(line);
            ValidateUnit(line.Unit, nameof(line.Unit));
            graph.Add(line.Unit);

            // A null candidate list is reported by ValidateLine below, so skip it here.
            foreach (var candidate in line.Candidates ?? [])
            {
                ArgumentNullException.ThrowIfNull(candidate);
                ValidateUnit(candidate.PackageUnit, nameof(candidate.PackageUnit));
                graph.Add(candidate.PackageUnit);
            }
        }

        // Cost every line. This also validates each line, so from here on Candidates isn't null.
        var lines = requestLines.Select(line => CalculateLine(line, graph)).ToArray();

        // Collect the currency of every priced product, not just the ones chosen: a cheaper price in
        // another currency can't be compared, so the whole recipe is refused rather than guessed at.
        var currencies = requestLines
            .SelectMany(line => line.Candidates)
            .Where(candidate => candidate.Price is not null)
            .Select(candidate => candidate.Price!.CurrencyCode.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (currencies.Length > 1)
        {
            throw new InvalidOperationException(
                "A recipe cannot compare or total prices in different currencies.");
        }

        // The subtotal covers only the lines that have a cost. The total and the cost per serving
        // are given only when every line has one, so a partial sum is never shown as the total.
        var knownSubtotal = lines
            .Where(line => line.Cost.HasValue)
            .Sum(line => line.Cost!.Value);
        var isComplete = lines.All(line => line.Cost.HasValue);

        // Line costs are already rounded to cents. The cost per serving is left unrounded; the HTTP
        // layer rounds it when it formats the response.
        return new RecipeCostResult(
            knownSubtotal,
            isComplete ? knownSubtotal : null,
            isComplete ? knownSubtotal / servings : null,
            // Null when no product has a price.
            currencies.FirstOrDefault(),
            isComplete,
            lines);
    }

    /// <summary>
    /// Checks each pair of units for one ingredient with the same rules as costing, without prices
    /// or stores.
    /// </summary>
    public IReadOnlyList<ConversionCheckResult> CheckConversions(ConversionCheckRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.IngredientId);
        ArgumentNullException.ThrowIfNull(request.Units);
        ArgumentNullException.ThrowIfNull(request.Pairs);
        ArgumentNullException.ThrowIfNull(request.Conversions);

        // Build the same graph and ingredient data that costing builds, so for the same units and
        // conversions this gives the same answer costing would.
        var graph = new UnitGraph(request.Units);
        var ingredient = new IngredientConversionData(
            request.IngredientId,
            request.Conversions,
            request.DensityGramsPerMl,
            request.RefusePercent);

        return request.Pairs.Select(pair =>
        {
            ArgumentNullException.ThrowIfNull(pair);
            // Unlike costing, units aren't added from the pairs, because a pair carries only ids.
            // Both units must already be in the request's unit list.
            if (!graph.Contains(pair.FromUnitId) || !graph.Contains(pair.ToUnitId))
            {
                throw new ArgumentException("Every unit in a pair must be in the unit list.");
            }

            // Report how the pair converts, or what is missing. The factor isn't needed here.
            var outcome = graph.Resolve(pair.FromUnitId, pair.ToUnitId, ingredient);
            return new ConversionCheckResult(pair.FromUnitId, pair.ToUnitId, outcome.Route, outcome.Missing);
        }).ToArray();
    }

    private static IngredientCostResult CalculateLine(RecipeLineInput line, UnitGraph graph)
    {
        ValidateLine(line);

        // No product is linked to this ingredient, so there is nothing to price it with.
        if (line.Candidates.Count == 0)
        {
            return Missing(line, "missing_product", []);
        }

        var ingredient = new IngredientConversionData(
            line.IngredientId,
            line.Conversions,
            line.DensityGramsPerMl,
            line.RefusePercent);
        // Products that have a price and convert, each with what this line would cost from it.
        var pricedCandidates = new List<(ProductCandidate Product, decimal Cost)>();
        // Products that have a price but can't be reached from the line's unit.
        var skipped = new List<SkippedProduct>();
        // Whether any product had a price, to tell missing_price from missing_conversion below.
        var hasPrice = false;
        foreach (var candidate in line.Candidates)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ValidateCandidate(line, candidate);
            // A product without a price can't be compared. It isn't listed as skipped, because
            // skipped products are the ones a conversion would fix.
            if (candidate.Price is null)
            {
                continue;
            }

            hasPrice = true;
            ValidatePrice(candidate, candidate.Price);

            // Find how many package units one line unit makes, through standard factors, the
            // ingredient's own conversions or its density.
            var conversion = graph.Resolve(line.Unit.UnitId, candidate.PackageUnit.UnitId, ingredient);
            if (!conversion.Converts)
            {
                // Record what would let this product be compared, such as a density.
                skipped.Add(new SkippedProduct(candidate.ProductId, conversion.Missing!));
                continue;
            }

            // Cost = the share of a package the line uses, times the package's price.
            // For example, 2 cups is 0.5 of a 4-cup package, so it costs half the package price.
            var quantityInPackageUnit = line.Quantity * conversion.Factor;
            var cost = quantityInPackageUnit / candidate.PackageQuantity * candidate.Price.Price;
            pricedCandidates.Add((candidate, cost));
        }

        // Choose the cheapest product, comparing unrounded costs. On a tie, the newer price wins;
        // a price with no date counts as the oldest.
        var selected = pricedCandidates
            .OrderBy(option => option.Cost)
            .ThenByDescending(option => option.Product.Price!.RecordedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

        // An empty list gives the default tuple, whose Product is null: no product could be costed.
        // Say whether that's because nothing had a price or because no price could be converted.
        if (selected.Product is null)
        {
            return Missing(line, hasPrice ? "missing_conversion" : "missing_price", skipped);
        }

        // Round only the chosen cost, to cents with halves away from zero. Skipped products are
        // returned even here, so the caller can show which other products a conversion would add.
        return new IngredientCostResult(
            line.RecipeIngredientId,
            line.IngredientId,
            selected.Product.ProductId,
            selected.Product.Price!.PriceId,
            decimal.Round(selected.Cost, 2, MidpointRounding.AwayFromZero),
            selected.Product.Price.CurrencyCode,
            selected.Product.Price.RecordedAt,
            selected.Product.Price.Source,
            null,
            skipped);
    }

    private static IngredientCostResult Missing(
        RecipeLineInput line,
        string issue,
        IReadOnlyList<SkippedProduct> skipped) =>
        // A line with no cost: the product, price and cost fields are all null, and the issue says why.
        new(line.RecipeIngredientId, line.IngredientId, null, null, null, null, null, null, issue, skipped);

    private static void ValidateLine(RecipeLineInput line)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentException.ThrowIfNullOrWhiteSpace(line.RecipeIngredientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(line.IngredientId);

        // A line must use some of the ingredient, so zero is refused.
        ValidateQuantity(line.Quantity, nameof(line.Quantity), allowZero: false);
        ValidateUnit(line.Unit, nameof(line.Unit));
        ArgumentNullException.ThrowIfNull(line.Candidates);
        ArgumentNullException.ThrowIfNull(line.Conversions);

        // A missing density is allowed and only means volume and weight can't be linked. A density
        // of zero or less is refused: it means nothing physically, and the unit graph divides by it.
        if (line.DensityGramsPerMl is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(line.DensityGramsPerMl),
                "Density must be greater than zero when supplied.");
        }
        
        // At 100% refuse nothing is edible, and the as-bought density would divide by zero.
        if (line.RefusePercent is < 0 or >= 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(line.RefusePercent),
                "Refuse must be at least 0% and less than 100%.");
        }
    }

    private static void ValidateCandidate(RecipeLineInput line, ProductCandidate candidate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.ProductId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.IngredientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate.ProductName);
        // A product for another ingredient would price the line with the wrong item.
        if (!string.Equals(line.IngredientId, candidate.IngredientId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The product does not belong to the recipe ingredient.");
        }
        // The line's cost divides by the package quantity, so it must be greater than zero.
        ValidateQuantity(candidate.PackageQuantity, nameof(candidate.PackageQuantity), allowZero: false);
        ValidateUnit(candidate.PackageUnit, nameof(candidate.PackageUnit));
    }

    private static void ValidatePrice(ProductCandidate product, PriceObservation price)
    {
        // A price attached to the wrong product would cost the line from someone else's package.
        if (!string.Equals(product.ProductId, price.ProductId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The price does not belong to the selected product.");
        }
        // A price of zero is allowed, for an item that was free.
        ValidateQuantity(price.Price, nameof(price.Price));
        // The currency is needed to check that every price in the recipe can be compared.
        if (string.IsNullOrWhiteSpace(price.CurrencyCode))
        {
            throw new ArgumentException("A price must include a currency code.");
        }
    }

    internal static void ValidateUnit(UnitDefinition unit, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(unit);
        // UnitGraph uses negative ids for its base nodes, so unit ids must be positive to avoid
        // colliding with them. ConversionToBase is divided by, so it must be positive too.
        if (unit.UnitId <= 0 || unit.ConversionToBase <= 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, "Unit conversion values must be positive.");
        }
        // UnitGraph files any other type under count, so an unknown type would convert wrongly
        // instead of failing.
        if (unit.UnitType is not ("weight" or "volume" or "count"))
        {
            throw new ArgumentException("Unit type must be weight, volume, or count.", parameterName);
        }
    }

    private static void ValidateQuantity(decimal value, string parameterName, bool allowZero = true)
    {
        // Negative values are always refused. Zero is refused too when allowZero is false.
        if (value < 0 || (!allowZero && value == 0))
        {
            throw new ArgumentOutOfRangeException(parameterName, "Quantity and price values must be nonnegative.");
        }
    }

    public static string FormatMoney(decimal amount) =>
        // Round to cents with halves away from zero, and always show two decimal places with a "."
        // separator, whatever the server's culture: 1.5 becomes "1.50".
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
}
