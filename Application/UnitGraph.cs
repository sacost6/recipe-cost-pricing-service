namespace RecipeCost.Pricing.Application;

// This file answers one question for the pricing service: "for this ingredient, how many of unit B
// is one of unit A?" Recipe costing asks it to compare a recipe line (2 cups of flour) with a
// product's package (a 5 lb bag). The ingredient page asks it, through
// PricingCalculator.CheckConversions, to show which units convert and what is missing.
//
// Start with UnitGraph, further down. The small types above it are its inputs and outputs.

/// <summary>How a quantity was converted from one unit to another.</summary>
/// <remarks>
/// <see cref="ConversionOutcome.Route"/> holds one of these. The backend and the frontend match
/// on the strings, so changing a value or adding one is an API change: update those callers too.
/// </remarks>
public static class ConversionRoutes
{
    /// <summary>The same unit, or standard factors within one measure (grams to pounds, cups to millilitres).</summary>
    public const string Standard = "standard";

    /// <summary>Through at least one of the ingredient's own unit conversions, and no density.</summary>
    public const string IngredientConversion = "conversion";

    /// <summary>Between volume and weight through the ingredient's density.</summary>
    public const string Density = "density";
}

/// <summary>What a conversion lacks when no route exists.</summary>
/// <remarks>
/// <see cref="ConversionOutcome.Missing"/> holds one of these, and it reaches the app as
/// <see cref="SkippedProduct.Missing"/> and <see cref="ConversionCheckResult.Missing"/>, so the
/// app can ask the user for the right data. As with <see cref="ConversionRoutes"/>, the backend
/// and the frontend match on the strings, so changing them is an API change.
/// </remarks>
public static class ConversionGaps
{
    /// <summary>A density would link the units: volume against weight.</summary>
    public const string Density = "density";

    /// <summary>A weight per item would link the units: a count against weight or volume.</summary>
    public const string ItemWeight = "item_weight";

    /// <summary>Nothing the app stores would link the units.</summary>
    public const string Route = "route";
}

/// <summary>What an ingredient adds to the standard unit factors.</summary>
/// <remarks>
/// The graph itself holds only units. This record is passed to each
/// <see cref="UnitGraph.Resolve"/> call and adds edges for that call only, which is how one graph
/// serves every ingredient in a recipe. Costing builds one per recipe line; the conversion check
/// builds one per request.
/// </remarks>
/// <param name="IngredientId">The ingredient being converted. Conversions for any other ingredient are skipped.</param>
/// <param name="Conversions">
/// The ingredient's own links between two units, such as 1 cup of flour to 125 grams. Each factor
/// must be greater than zero.
/// </param>
/// <param name="DensityGramsPerMl">
/// Edible grams per millilitre, as USDA measures it, or null when unknown. Without it, volume and
/// weight link only through <paramref name="Conversions"/>. Greater than zero when supplied.
/// </param>
/// <param name="RefusePercent">
/// The share of what is bought that isn't eaten (peel, stems, bones), from 0 up to but not including 100.
/// It applies only to density: a recipe measures the edible part by volume, and a store sells the whole
/// item by weight.
/// </param>
public sealed record IngredientConversionData(
    string IngredientId,
    IReadOnlyList<UnitConversion> Conversions,
    decimal? DensityGramsPerMl,
    decimal RefusePercent);

/// <summary>
/// The result of resolving a conversion. When it converts, one of the source unit is
/// <see cref="Factor"/> of the target unit and <see cref="Route"/> says how. Otherwise
/// <see cref="Missing"/> says what would link them.
/// </summary>
/// <param name="Factor">
/// How many target units one source unit makes: 16 for cups to tablespoons. Multiply a quantity in
/// the source unit by it to get the quantity in the target unit. Zero when it doesn't convert.
/// </param>
/// <param name="Route">One of <see cref="ConversionRoutes"/>, or null when it doesn't convert.</param>
/// <param name="Missing">One of <see cref="ConversionGaps"/> when it doesn't convert, otherwise null.</param>
public readonly record struct ConversionOutcome(decimal Factor, string? Route, string? Missing)
{
    /// <summary>Whether a route was found. Exactly one of <see cref="Route"/> and <see cref="Missing"/> is set.</summary>
    public bool Converts => Route is not null;
}

/// <summary>
/// Converts quantities through one graph of units. Each unit links to its measure's base
/// (grams, millilitres or each) by its standard factor. The ingredient's own conversions link
/// specific units, so they chain through standard factors: a cup-to-gram conversion also prices
/// a product sold in pounds. Density links the volume and weight bases. Item weights, which will
/// link count and weight, aren't stored yet; a conversion that needs one reports it as missing.
/// </summary>
/// <remarks>
/// <para>
/// Routes are tried in order, and the first that works is used: standard factors, then the
/// ingredient's conversions, then density. So the user's own conversions win over density.
/// </para>
/// <para>
/// <b>Why a graph.</b> Most conversions take more than one step. A recipe says 2 cups of sugar,
/// the store sells a 4 lb bag, and the user has said that 1 cup of sugar is 200 g. No single stored
/// number links cups to pounds, but cups reach grams through the user's conversion and grams reach
/// pounds through a standard factor. With units as nodes and every known factor as an edge, a
/// breadth-first search finds that chain however its steps are mixed.
/// </para>
/// <para>
/// <b>Nodes.</b> One node per unit, keyed by its unit id, which is always positive. Plus three base
/// nodes with negative ids, one per measure: <c>WeightBase</c> (grams), <c>VolumeBase</c>
/// (millilitres) and <c>CountBase</c> (each).
/// </para>
/// <para>
/// <b>Edges.</b> None are stored. <c>Neighbours</c> works them out during each search, from the
/// units and the ingredient passed to <see cref="Resolve"/>. Every edge works both ways: going
/// against it uses the reciprocal of its factor.
/// </para>
/// <list type="bullet">
/// <item><description>
/// Standard: each unit to its measure's base, by <see cref="UnitDefinition.ConversionToBase"/>.
/// 1 pound makes 453.59237 grams. Always present.
/// </description></item>
/// <item><description>
/// Ingredient conversion: between the two units a <see cref="UnitConversion"/> names, by its factor.
/// It can join any two units, including units of different measures.
/// </description></item>
/// <item><description>
/// Density: <c>VolumeBase</c> to <c>WeightBase</c>, by the as-purchased grams per millilitre
/// (density adjusted for refuse). Only when the ingredient has a density.
/// </description></item>
/// <item><description>
/// Item weight: <c>CountBase</c> to <c>WeightBase</c>. Not stored yet, so it appears only as a
/// placeholder when working out what is missing.
/// </description></item>
/// </list>
/// <code>
///   cup  --+                                             +-- gram
///   tbsp --+-- VolumeBase ==== density ==== WeightBase --+-- pound
///   ml   --+   (millilitres)                (grams)      +-- ounce
///                                               :
///                                               :  item weight (not stored yet)
///                                               :
///   each --+-- CountBase .......................+
///   dozen -+   (each)
///
///   Units shown are examples. An ingredient conversion adds one more edge between any two
///   units, such as cup -- 200 -- gram for sugar, which crosses measures without a density.
/// </code>
/// <para>
/// <b>Factors multiply along a route.</b> Each edge says how many of the next node one of the current
/// node makes, so the product of the factors along a route is the answer. For sugar with
/// 1 cup = 200 g, cups to pounds goes:
/// </para>
/// <code>
///   cup --x 200--> gram --x 1--> WeightBase --x 1/453.59237--> pound
///   1 cup = 200 x 1 / 453.59237 = 0.4409 lb
/// </code>
/// <para>
/// With no conversion but a density of 0.5 g/ml, the same pair goes through density instead:
/// cup (x 236.5882365) to VolumeBase, (x 0.5) to WeightBase, (x 1/453.59237) to pound, which is
/// 0.2608 lb.
/// </para>
/// <para>
/// <b>Lifetime.</b> PricingCalculator builds a new graph for each request from the full unit list
/// the backend sends, then calls <see cref="Resolve"/> once per pair of units it needs. Nothing is
/// cached between calls.
/// </para>
/// </remarks>
public sealed class UnitGraph
{
    // The base node for each measure: grams, millilitres and each. Units link to their base, never
    // straight to each other, so n units need n standard edges instead of one per pair, and any two
    // units of a measure are two steps apart. PricingCalculator.ValidateUnit refuses unit ids of
    // zero or less, so these negative ids can never collide with a real unit.
    private const int WeightBase = -1;
    private const int VolumeBase = -2;
    private const int CountBase = -3;

    // Every unit in the graph, by id: its measure and its standard factor.
    private readonly Dictionary<int, UnitDefinition> _units = [];

    // The units of each measure, keyed by base node id. This is the unit-to-base edge seen from the
    // other end: it lets the search step from a base node out to every unit of that measure.
    private readonly Dictionary<int, List<UnitDefinition>> _unitsByBase = [];

    /// <summary>Builds a graph from a list of units. See <see cref="Add"/> for duplicates and validation.</summary>
    /// <param name="units">
    /// Every unit the app knows, not only the two being converted: a route may pass through a unit
    /// neither end uses, such as grams between a cup-to-gram conversion and a package sold in pounds.
    /// </param>
    public UnitGraph(IEnumerable<UnitDefinition> units)
    {
        ArgumentNullException.ThrowIfNull(units);
        foreach (var unit in units)
        {
            Add(unit);
        }
    }

    /// <summary>Adds a unit. A unit id that is already present keeps its first definition.</summary>
    /// <remarks>
    /// PricingCalculator adds the full unit list first, then each recipe line's and package's unit in
    /// case the list left one out. Because the first definition wins, the full list is the one used.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="unit"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The unit id or standard factor is zero or less.</exception>
    /// <exception cref="ArgumentException">The unit type isn't weight, volume or count.</exception>
    public void Add(UnitDefinition unit)
    {
        PricingCalculator.ValidateUnit(unit, nameof(unit));

        // A unit already in the graph is ignored. Going on would also list it twice under its base.
        if (!_units.TryAdd(unit.UnitId, unit))
        {
            return;
        }

        // File the unit under its measure's base, so a search that reaches the base can step to it.
        var baseNode = BaseOf(unit.UnitType);
        if (!_unitsByBase.TryGetValue(baseNode, out var members))
        {
            members = [];
            _unitsByBase[baseNode] = members;
        }
        members.Add(unit);
    }

    /// <summary>Whether a unit id is in the graph.</summary>
    /// <remarks>
    /// The conversion check uses it to refuse pairs whose units weren't sent. <see cref="Resolve"/>
    /// doesn't need it: a unit the graph doesn't know is allowed there and just has no standard edge.
    /// </remarks>
    public bool Contains(int unitId) => _units.ContainsKey(unitId);

    /// <summary>
    /// Finds how many <paramref name="toUnitId"/> one <paramref name="fromUnitId"/> makes for one
    /// ingredient, and by which route, or what is missing when no route exists.
    /// </summary>
    /// <param name="fromUnitId">The unit to convert from: in costing, the recipe line's unit.</param>
    /// <param name="toUnitId">The unit to convert to: in costing, the product package's unit.</param>
    /// <param name="ingredient">The ingredient's conversions, density and refuse. They add edges for this call only.</param>
    /// <remarks>
    /// A unit id the graph doesn't know isn't an error. It has no standard edge, so only an ingredient
    /// conversion that names it can reach it. Without one, the result is <see cref="ConversionGaps.Route"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="ingredient"/>, its conversion list or one of its conversions is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A conversion factor or the density is zero or less, or refuse is outside 0 up to but not including 100.
    /// </exception>
    public ConversionOutcome Resolve(int fromUnitId, int toUnitId, IngredientConversionData ingredient)
    {
        ArgumentNullException.ThrowIfNull(ingredient);

        // Check the ingredient's data before anything else, even for the trivial cases below, so bad
        // data fails on every call rather than only on the calls that reach the search.
        var conversions = IngredientEdges(ingredient);
        var density = AsPurchasedDensity(ingredient);

        // Step 1, the same unit: one of it is one of itself. This holds even for a unit the graph
        // doesn't know.
        if (fromUnitId == toUnitId)
        {
            return new ConversionOutcome(1m, ConversionRoutes.Standard, null);
        }

        // Step 2, the same measure: divide the standard factors. A cup is 236.588 ml and a tablespoon
        // is 14.787 ml, so a cup is 236.588 / 14.787 = 16 tablespoons. This gives the same answer as
        // a search through the base node, without searching. It also means that within one measure an
        // ingredient's conversion is never used, even when it disagrees: 1 cup = 240 ml loses to the
        // standard 236.588 ml.
        if (_units.TryGetValue(fromUnitId, out var from) &&
            _units.TryGetValue(toUnitId, out var to) &&
            string.Equals(from.UnitType, to.UnitType, StringComparison.Ordinal))
        {
            return new ConversionOutcome(
                from.ConversionToBase / to.ConversionToBase,
                ConversionRoutes.Standard,
                null);
        }

        // Step 3, the ingredient's conversions, without density. Standard edges alone never leave a
        // measure, and pairs within one measure were answered in step 2, so any route found here uses
        // at least one conversion. That is why it is reported as a conversion route.
        if (TryFind(fromUnitId, toUnitId, conversions, density: null, linkItemWeight: false, out var factor))
        {
            return new ConversionOutcome(factor, ConversionRoutes.IngredientConversion, null);
        }

        // Step 4, add density. Step 3 found no route without it, so any route found now crosses the
        // density edge. The route may use conversions as well, such as 1 each = 50 ml followed by
        // density to reach grams. It is still reported as a density route.
        if (density is not null &&
            TryFind(fromUnitId, toUnitId, conversions, density, linkItemWeight: false, out factor))
        {
            return new ConversionOutcome(factor, ConversionRoutes.Density, null);
        }

        // No route: report what would make one.
        return new ConversionOutcome(0m, null, Diagnose(fromUnitId, toUnitId, conversions, density));
    }

    /// <summary>
    /// Works out what would let two units convert, once every real route has failed. Returns one of
    /// <see cref="ConversionGaps"/>.
    /// </summary>
    /// <remarks>
    /// It adds the missing links one at a time as placeholders and searches again. When a placeholder
    /// connects the units, that link is what is missing. A placeholder's factor is 1, since only
    /// whether a route exists matters here, and the factor found is thrown away.
    /// </remarks>
    private string Diagnose(int fromUnitId, int toUnitId, IReadOnlyList<UnitConversion> conversions, decimal? density)
    {
        // Would a density connect them? Volume against weight ends here. This also covers a route
        // that needs a conversion as well as the density: with 1 each = 150 g, tablespoons reach each
        // through grams once a density links tablespoons to grams. The check is skipped when the
        // ingredient has a density, because Resolve already tried that density and it wasn't enough.
        if (density is null &&
            TryFind(fromUnitId, toUnitId, conversions, density: 1m, linkItemWeight: false, out _))
        {
            return ConversionGaps.Density;
        }

        // Would an item weight connect them? A count against weight ends here.
        //
        // A count against volume needs both an item weight and a density. Ask for the item weight
        // first: once it exists, the next check reports the density if that is still missing.
        //
        // With both links in place, every unit in the graph reaches every other, so this fails only
        // when a unit isn't in the graph and no conversion names it. Today's callers always put both
        // units in the graph, so the route gap is a safety net.
        return TryFind(fromUnitId, toUnitId, conversions, density ?? 1m, linkItemWeight: true, out _)
            ? ConversionGaps.ItemWeight
            : ConversionGaps.Route;
    }

    /// <summary>Breadth-first search. <paramref name="factor"/> is how many target units one source unit makes.</summary>
    /// <param name="fromUnitId">Where the search starts. It may be a unit the graph doesn't know.</param>
    /// <param name="toUnitId">The unit to reach.</param>
    /// <param name="conversions">The ingredient's conversions, already checked by <see cref="IngredientEdges"/>.</param>
    /// <param name="density">
    /// As-purchased grams per millilitre to link volume and weight, or null to leave them unlinked.
    /// <see cref="Diagnose"/> passes 1 as a placeholder.
    /// </param>
    /// <param name="linkItemWeight">Whether to link count and weight with a placeholder. Only <see cref="Diagnose"/> sets it.</param>
    /// <param name="factor">How many target units one source unit makes when a route is found, otherwise zero.</param>
    /// <returns>Whether any route joins the two units.</returns>
    /// <remarks>
    /// <para>
    /// The factor is the product of the edge factors along the route found. Breadth-first means that
    /// route has the fewest steps.
    /// </para>
    /// <para>
    /// When the data agrees with itself, every route gives the same factor, so which route is found
    /// doesn't matter. When it doesn't, such as two conversions for 1 cup (200 g and 125 g), the route
    /// found first wins: fewer steps first, then the order <see cref="Neighbours"/> lists edges in
    /// (standard, then conversions in list order, then density).
    /// </para>
    /// <para>
    /// Decimal rounds after each multiplication, so a factor from a long route can differ from a
    /// direct division in its last digits. The tests round before comparing for this reason.
    /// </para>
    /// </remarks>
    private bool TryFind(
        int fromUnitId,
        int toUnitId,
        IReadOnlyList<UnitConversion> conversions,
        decimal? density,
        bool linkItemWeight,
        out decimal factor)
    {
        // factors[node] is how many of that node one source unit makes. Being in the dictionary also
        // marks a node as reached, and a node keeps the factor of the first route that reaches it.
        var factors = new Dictionary<int, decimal> { [fromUnitId] = 1m };

        // Nodes reached but not yet expanded, oldest first. That order is what makes the search
        // breadth-first.
        var pending = new Queue<int>();
        pending.Enqueue(fromUnitId);

        while (pending.TryDequeue(out var node))
        {
            // Stop when the target comes off the queue. Its factor was fixed when it was first reached.
            if (node == toUnitId)
            {
                factor = factors[node];
                return true;
            }

            // Reach each neighbour not reached before, carrying the factor forward. TryAdd fails for a
            // node already reached, which also stops the search from going round in circles: every
            // edge has a reverse edge, so the node just left is always a neighbour.
            foreach (var (next, multiplier) in Neighbours(node, conversions, density, linkItemWeight))
            {
                if (factors.TryAdd(next, factors[node] * multiplier))
                {
                    pending.Enqueue(next);
                }
            }
        }

        // Every node reachable from the source was expanded without meeting the target.
        factor = 0m;
        return false;
    }

    /// <summary>Each neighbour, with how many of it one of <paramref name="node"/> makes.</summary>
    /// <remarks>
    /// Edges are worked out here on every call, from the units and the ingredient's data, rather
    /// than stored. Each edge is listed from both ends, the far end with the reciprocal factor, so the
    /// search can walk it either way. The order edges are listed in breaks ties between routes of the
    /// same length; see <see cref="TryFind"/>.
    /// </remarks>
    private IEnumerable<(int Node, decimal Multiplier)> Neighbours(
        int node,
        IReadOnlyList<UnitConversion> conversions,
        decimal? density,
        bool linkItemWeight)
    {
        // Standard edges. A unit node has one, up to its base: 1 pound makes 453.59237 grams. A base
        // node has one down to each unit of its measure: 1 gram makes 1 / 453.59237 pounds. A node
        // that is neither, meaning a unit the graph doesn't know, has none.
        if (_units.TryGetValue(node, out var unit))
        {
            yield return (BaseOf(unit.UnitType), unit.ConversionToBase);
        }
        else if (_unitsByBase.TryGetValue(node, out var members))
        {
            foreach (var member in members)
            {
                yield return (member.UnitId, 1m / member.ConversionToBase);
            }
        }

        // Ingredient conversions, both ways. 1 cup = 200 g gives cup to gram (x 200) and gram to cup
        // (x 1/200). This scans every conversion for every node expanded; an ingredient has only a
        // handful, so that costs little.
        foreach (var conversion in conversions)
        {
            if (conversion.FromUnitId == node)
            {
                yield return (conversion.ToUnitId, conversion.ConversionFactor);
            }
            if (conversion.ToUnitId == node)
            {
                yield return (conversion.FromUnitId, 1m / conversion.ConversionFactor);
            }
        }

        // Density joins the two base nodes only, millilitres and grams. Volume units reach it through
        // their standard edge to VolumeBase, and weight units through WeightBase. Going from weight to
        // volume divides, which gives the edible volume a weight bought yields.
        if (density is { } gramsPerMl)
        {
            if (node == VolumeBase)
            {
                yield return (WeightBase, gramsPerMl);
            }
            if (node == WeightBase)
            {
                yield return (VolumeBase, 1m / gramsPerMl);
            }
        }

        // The placeholder item weight, used only by Diagnose: it joins each and grams with a made-up
        // factor of 1. Real item weights aren't stored yet. When they are, a real edge carrying the
        // ingredient's grams per item would take this place, the way density does above.
        if (linkItemWeight)
        {
            if (node == CountBase)
            {
                yield return (WeightBase, 1m);
            }
            if (node == WeightBase)
            {
                yield return (CountBase, 1m);
            }
        }
    }

    /// <summary>
    /// The ingredient's own conversions, checked. Conversions for another ingredient are skipped
    /// rather than refused.
    /// </summary>
    /// <exception cref="ArgumentNullException">The conversion list or one of its conversions is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A conversion's factor is zero or less.</exception>
    private static IReadOnlyList<UnitConversion> IngredientEdges(IngredientConversionData ingredient)
    {
        ArgumentNullException.ThrowIfNull(ingredient.Conversions);
        var edges = new List<UnitConversion>();
        foreach (var conversion in ingredient.Conversions)
        {
            ArgumentNullException.ThrowIfNull(conversion);
            // Ingredient ids must match exactly: case-sensitive, with no trimming.
            if (!string.Equals(conversion.IngredientId, ingredient.IngredientId, StringComparison.Ordinal))
            {
                continue;
            }
            // The reverse edge divides by the factor, and a factor of zero would make every route
            // through it zero, so it must be greater than zero.
            if (conversion.ConversionFactor <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(ingredient.Conversions),
                    "Ingredient conversion factors must be greater than zero.");
            }
            edges.Add(conversion);
        }
        return edges;
    }

    /// <summary>Grams as bought per edible millilitre, or null without a density.</summary>
    /// <remarks>
    /// <para>
    /// A density says what the edible part weighs: a cup of chopped onion is 160 g. A store sells
    /// whole onions, peel and all. With 10% refuse only 90% of what is bought is eaten, so 160 g of
    /// chopped onion takes 160 / 0.9 = 177.8 g of onions as bought. Dividing the density by the
    /// edible share here puts the refuse into the density edge, so both directions get it: volume to
    /// weight gives the weight to buy, and weight to volume gives the edible volume it yields.
    /// </para>
    /// <para>
    /// Refuse touches nothing else. Weight against weight, and routes through the ingredient's own
    /// conversions, use their factors as they are.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Refuse is outside 0 up to but not including 100, or the density is zero or less.
    /// </exception>
    private static decimal? AsPurchasedDensity(IngredientConversionData ingredient)
    {
        // Refuse is checked even when there is no density, so an invalid value is never let through.
        // At 100% nothing is edible, and the division below would be by zero.
        if (ingredient.RefusePercent is < 0 or >= 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ingredient.RefusePercent),
                "Refuse must be at least 0% and less than 100%.");
        }
        // No density means no density edge, not an error.
        if (ingredient.DensityGramsPerMl is null)
        {
            return null;
        }
        // The reverse density edge divides by it, and a density of zero or less means nothing physically.
        if (ingredient.DensityGramsPerMl <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ingredient.DensityGramsPerMl),
                "Density must be greater than zero when supplied.");
        }
        // Edible grams per ml divided by the edible share. With 0% refuse the share is 1 and the
        // density is unchanged.
        return ingredient.DensityGramsPerMl.Value / (1m - ingredient.RefusePercent / 100m);
    }

    // The base node of a measure. Any type other than weight or volume is filed under count, but
    // only valid types get here: Add validates each unit's type before calling this, and Neighbours
    // calls it only for units already added.
    private static int BaseOf(string unitType) => unitType switch
    {
        "weight" => WeightBase,
        "volume" => VolumeBase,
        _ => CountBase,
    };
}
