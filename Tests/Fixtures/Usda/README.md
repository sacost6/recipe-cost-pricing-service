# USDA FoodData Central fixtures

Real responses from the [FoodData Central API](https://fdc.nal.usda.gov/api-guide), captured on 2026-12-09 for the unit conversion work in `notes/conversion-gaps-plan.md`. Tests use them so that parsing is checked against what USDA actually returns, with no network calls.

`RecipeCost.Pricing.csproj` and `.dockerignore` exclude everything under `Tests/`, so none of this is built into or shipped with the service.

## How they were captured

The requests are the ones `Integrations/UsdaFoodDataClient.cs` sent at the time:

- `food/`: `GET food/{fdcId}?format=full`
- `search/`: `POST foods/search` with `{"query": "...", "dataType": ["Foundation", "SR Legacy", "Survey (FNDDS)"], "pageSize": 25}`. The `-200` file uses `"pageSize": 200`, which is what the client has asked for since phase 1. The 25-result files are still enough for the ordering tests.
- `branded/`: `POST foods/search` with `{"query": "<three UPC forms>", "dataType": ["Branded"], "pageSize": 10}`. The not-found file used `"pageSize": 5` and one UPC form.

Each file was then trimmed:

- Food details: only `foodNutrients` is removed.
- Search results: `aggregations` is removed. Each food keeps only `fdcId`, `dataType`, `description`, `additionalDescriptions`, `commonNames`, `foodCategory`, `brandOwner`, `brandName`, `gtinUpc`, `ndbNumber`, `foodCode`, `packageWeight`, `servingSize`, `servingSizeUnit`, `householdServingFullText`, `foodMeasures`, `publishedDate` and `score`.

Nothing else was edited. No file contains the API key.

## Food details

"Before phase 1" is what `GetDensitySuggestionsAsync` returned from the file at the baseline commit. "Since phase 1" lists the volume portions it returns now that the parser reads SR Legacy `modifier` and FNDDS `portionDescription`. `UsdaDensitySuggestionTests` checks the count for every file.

| File | Data type | Food | Before phase 1 | Since phase 1 |
|---|---|---|---|---|
| `168894.json` | SR Legacy | Wheat flour, all-purpose, enriched, bleached | none | cup 125 g |
| `789890.json` | Foundation | Flour, wheat, all-purpose, enriched, bleached | none | none: only a RACC serving (30 g) |
| `171265.json` | SR Legacy | Milk, whole, 3.25% | none | fl oz 30.5 g, cup 244 g, tbsp 15 g, quart 976 g |
| `746782.json` | Foundation | Milk, whole, 3.25% | cup 249 g | cup 249 g |
| `2705385.json` | FNDDS | Milk, whole | none | 1 cup 244 g, 1 fl oz 30.5 g |
| `170000.json` | SR Legacy | Onions, raw | none | cup, chopped 160 g; cup, sliced 115 g; tbsp chopped 10 g |
| `790646.json` | Foundation | Onions, yellow, raw | none | none. Its "Onion, Edible" 143 g is an item weight (phase 3). |
| `2709795.json` | FNDDS | Onions, raw | none | 1 cup 160 g |
| `173410.json` | SR Legacy | Butter, salted | none | cup 227 g, tbsp 14.2 g |
| `790508.json` | Foundation | Butter, stick, salted | none | none: no portions at all |
| `2710155.json` | FNDDS | Butter, stick | none | 1 cup 224 g, 1 tablespoon 14 g |
| `168833.json` | SR Legacy | Sugars, brown | none | cup packed 220 g, cup unpacked 145 g, tsp packed 4.6 g, tsp unpacked 3.0 g, tsp brownulated 3.2 g |
| `2710260.json` | FNDDS | Sugar, brown | none | 1 cup, NFS 220 g; 1 teaspoon, NFS 4.6 g |

That was 1 volume portion before phase 1 and is 23 now.

What the parser has to handle:

- **SR Legacy:** `measureUnit.name` is `"undetermined"`, and the unit is in `modifier` (`"cup"`, `"cup, chopped"`, `"tbsp chopped"`). The label is the amount and the modifier ("1 cup packed", "1 cup unpacked"), so the two can be told apart.
- **FNDDS:** there's no `amount` field at all, and `modifier` is a numeric code such as `"10205"`. The quantity and unit are in `portionDescription` (`"1 cup"`, `"1 cup, NFS"`).
- **FNDDS traps:** `"Guideline amount per fl oz of beverage"` (2.5 g) and `"Guideline amount per cup of hot cereal"` (61 g) contain a unit but aren't portions of that size. Only accept a description that starts with a quantity followed by a unit. The regex used before phase 1 matched both.
- **Foundation:** portions are sparse. They carry a real `measureUnit` (`"cup"`, `"RACC"`, `"Onion"`), and some foods have none.
- **Portion IDs:** SR Legacy portion `id` values match the bulk download's `food_portion.csv` (flour's cup is 83944 in both), so seeded defaults can store the same IDs the API returns.

### Refuse

The API doesn't return refuse, but SR Legacy food details include `ndbNumber` (flour 20081, onion 11282). Since phase 2 the client looks that up in the bundled SR28 refuse table, `Integrations/UsdaRefuseData.json`, and adds the refuse to every density suggestion for the food. `UsdaRefuseTests` checks three fixtures:

- `170000.json` (onion): 10%, "Stem ends, sprouts and defects".
- `168894.json` (flour): 0%. SR28 lists no refuse for it.
- `2705385.json` (FNDDS milk): no `ndbNumber`, so 0%.

Rebuild the table from the SR28 download with `python -I pricing-service/scripts/build_usda_refuse_data.py <sr28-dir>`.

## Search results

| File | Query | What it shows |
|---|---|---|
| `flour.json` | flour | All-purpose flour isn't in the first 25 results. The list opens with arrowroot and carob flour. |
| `flour-200.json` | flour | The same search with 200 results: all-purpose flour (168894) is at position 107 of 165. |
| `all-purpose-flour.json` | wheat flour white all-purpose | A specific query does find it, at position 2. |
| `milk.json` | milk | Whole milk from SR Legacy (171265) isn't in the first 25. With 200 results it's at position 200 of 463. |
| `onion.json`, `butter.json`, `brown-sugar.json` | | The other fixture foods, for search ordering tests. |

The table describes USDA's own order. Since phase 1 the client re-ranks the results, and `UsdaSearchTests` checks that the food chosen in `backend/data/ingredient_defaults/densities.csv` comes first for each of these queries.

Search results include `foodMeasures` (portions) only for FNDDS foods. SR Legacy and Foundation results have none. To rank foods with a volume portion first, the client therefore uses bundled SR Legacy portion data (`Integrations/UsdaSearchData.json`) instead of a detail call per result.

## Branded lookups by UPC

USDA search matches a UPC typed as the query exactly, and a query with several UPC forms matches any of them. One call can therefore try every form.

| File | Query | Result |
|---|---|---|
| `upc-one-record.json` | `011150046244 01115004624 0011150046244` | 1 record: diced tomatoes, 0.5 cup 121 g, package 14.5 oz/411 g |
| `upc-two-records.json` | `011110870995 01111087099 0011110870995`, from Kroger ID `0001111087099` | 2 records for the same product: an 11-digit UPC from 2023 and the 12-digit UPC from 2021. Use the most recent `publishedDate`. |
| `upc-not-found.json` | `011110883186`, from Kroger ID `0001111088318` | No match. The Kroger sugar used in frontend tests isn't in USDA's data. |
