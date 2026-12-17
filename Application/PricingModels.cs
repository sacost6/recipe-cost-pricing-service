using System.Text.Json.Serialization;

namespace RecipeCost.Pricing.Application;

// Number fields marked AllowReadingFromString also accept JSON strings: the backend sends Postgres
// numerics as strings so they keep their precision.

/// <summary>A unit of measure and its standard factor.</summary>
/// <param name="UnitId">Greater than zero.</param>
/// <param name="UnitType">"weight", "volume" or "count". Units of one type convert by their standard factors.</param>
/// <param name="ConversionToBase">
/// How many of the type's base unit (grams, millilitres or each) one of this unit is: 453.59237 for a
/// pound. Greater than zero.
/// </param>
public sealed record UnitDefinition(
    int UnitId,
    string UnitType,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal ConversionToBase);

/// <summary>
/// An ingredient's own link between two units, such as 1 cup of flour to 125 grams. It works in both
/// directions and chains through standard factors.
/// </summary>
/// <param name="IngredientId">The ingredient it belongs to. Conversions for any other ingredient are ignored.</param>
/// <param name="ConversionFactor">
/// How many of <paramref name="ToUnitId"/> one of <paramref name="FromUnitId"/> makes. Greater than zero.
/// </param>
public sealed record UnitConversion(
    string IngredientId,
    int FromUnitId,
    int ToUnitId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal ConversionFactor);

/// <summary>A price seen for one product.</summary>
/// <param name="ProductId">Must match the product the price is attached to.</param>
/// <param name="Price">The price of one whole package, in <paramref name="CurrencyCode"/>. Zero or more.</param>
/// <param name="CurrencyCode">Such as USD. Every price in one request must use the same currency.</param>
/// <param name="RecordedAt">
/// When the price was seen. When two products cost the same for a line, the newer price wins; no date
/// counts as oldest.
/// </param>
/// <param name="Source">Where the price came from, such as manual or kroger. Passed through to the line's result.</param>
public sealed record PriceObservation(
    string PriceId,
    string ProductId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Price,
    string CurrencyCode,
    DateTimeOffset? RecordedAt,
    string? Source);

/// <summary>A product that could supply a recipe line's ingredient, in one package size.</summary>
/// <param name="IngredientId">Must match the line's ingredient.</param>
/// <param name="PackageQuantity">How much one package holds, in <paramref name="PackageUnit"/>. Greater than zero.</param>
/// <param name="Price">The package's price, or null when none is known. A product without a price isn't compared.</param>
public sealed record ProductCandidate(
    string ProductId,
    string ProductName,
    string IngredientId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal PackageQuantity,
    UnitDefinition PackageUnit,
    PriceObservation? Price);

/// <summary>One ingredient line of a recipe, with the products that could supply it.</summary>
/// <param name="RecipeIngredientId">The recipe line's id, returned on its result.</param>
/// <param name="Quantity">How much the recipe uses, in <paramref name="Unit"/>. Greater than zero.</param>
/// <param name="DensityGramsPerMl">Edible grams per millilitre, or null when unknown. It links volume and weight.</param>
/// <param name="Candidates">The products to compare. The cheapest one whose package unit converts prices the line.</param>
/// <param name="Conversions">The ingredient's own unit conversions. Conversions for any other ingredient are ignored.</param>
/// <param name="RefusePercent">
/// The share of what is bought that isn't eaten, from 0 up to but not including 100. Applied when
/// converting through density. Older callers omit it, which means 0.
/// </param>
public sealed record RecipeLineInput(
    string RecipeIngredientId,
    string IngredientId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    UnitDefinition Unit,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal? DensityGramsPerMl,
    IReadOnlyList<ProductCandidate> Candidates,
    IReadOnlyList<UnitConversion> Conversions,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal RefusePercent = 0m);

/// <summary>A priced product left out of a line's comparison, and what would let it be compared.</summary>
/// <param name="Missing">One of <see cref="ConversionGaps"/>.</param>
public sealed record SkippedProduct(string ProductId, string Missing);

/// <summary>
/// One line's cost from its cheapest product, or why it has none. The product, price and cost fields
/// are null exactly when <see cref="Issue"/> is set.
/// </summary>
/// <param name="ProductId">The cheapest product whose package unit converts from the line's unit.</param>
/// <param name="PriceId">The chosen product's price.</param>
/// <param name="Cost">What the line's quantity costs at the chosen package's price, rounded to 2 decimal places.</param>
/// <param name="CurrencyCode">The currency of <paramref name="Cost"/>.</param>
/// <param name="PriceRecordedAt">When the chosen price was seen.</param>
/// <param name="Source">Where the chosen price came from, as <see cref="PriceObservation.Source"/> gave it.</param>
/// <param name="Issue">
/// Why the line has no cost: missing_product when it has no products, missing_price when none of its
/// products has a price, missing_conversion when no priced product's package unit converts from the
/// line's unit. Null when the line has a cost.
/// </param>
/// <param name="SkippedProducts">
/// Priced products whose package unit couldn't be reached from the line's unit. The line can still be
/// costed from another product.
/// </param>
public sealed record IngredientCostResult(
    string RecipeIngredientId,
    string IngredientId,
    string? ProductId,
    string? PriceId,
    decimal? Cost,
    string? CurrencyCode,
    DateTimeOffset? PriceRecordedAt,
    string? Source,
    string? Issue,
    IReadOnlyList<SkippedProduct> SkippedProducts);

/// <summary>A recipe unit and a package unit to check.</summary>
public sealed record ConversionPair(int FromUnitId, int ToUnitId);

/// <summary>
/// Asks, for one ingredient and without any store, whether each pair of units converts.
/// The ingredient page uses it, so it applies the same rules as recipe costing.
/// </summary>
/// <param name="Units">
/// Every unit, so conversions can chain through units no pair uses. Both units of each pair must be here.
/// </param>
/// <param name="DensityGramsPerMl">Edible grams per millilitre, or null when unknown. It links volume and weight.</param>
/// <param name="Conversions">The ingredient's own unit conversions. Conversions for any other ingredient are ignored.</param>
/// <param name="RefusePercent">
/// The share of what is bought that isn't eaten, from 0 up to but not including 100. Applied when
/// converting through density. Older callers omit it, which means 0.
/// </param>
public sealed record ConversionCheckRequest(
    string IngredientId,
    IReadOnlyList<UnitDefinition> Units,
    IReadOnlyList<ConversionPair> Pairs,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal? DensityGramsPerMl,
    IReadOnlyList<UnitConversion> Conversions,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal RefusePercent = 0m);

/// <summary>Whether one pair of units converts, and how. Exactly one of Route and Missing is set.</summary>
/// <param name="Route">One of <see cref="ConversionRoutes"/>, or null when the pair doesn't convert.</param>
/// <param name="Missing">One of <see cref="ConversionGaps"/> when the pair doesn't convert.</param>
public sealed record ConversionCheckResult(int FromUnitId, int ToUnitId, string? Route, string? Missing);

/// <summary>A recipe's cost, with each line's result.</summary>
/// <param name="KnownSubtotal">The sum of the lines that have a cost, even when other lines don't.</param>
/// <param name="TotalCost">The whole recipe's cost, or null when any line has no cost.</param>
/// <param name="CostPerServing">
/// <paramref name="TotalCost"/> divided by the servings, unrounded, or null when the total is.
/// </param>
/// <param name="CurrencyCode">The one currency every price in the request uses, or null when there are no prices.</param>
/// <param name="IsComplete">Whether every line has a cost, so the total is known.</param>
/// <param name="Lines">One result per line, in request order.</param>
public sealed record RecipeCostResult(
    decimal KnownSubtotal,
    decimal? TotalCost,
    decimal? CostPerServing,
    string? CurrencyCode,
    bool IsComplete,
    IReadOnlyList<IngredientCostResult> Lines);
