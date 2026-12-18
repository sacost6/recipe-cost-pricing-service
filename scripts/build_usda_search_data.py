"""Build Integrations/UsdaSearchData.json, which ranks USDA search results.

usage (from the repository root):
    python -I pricing-service/scripts/build_usda_search_data.py <sr-legacy-csv-dir>

<sr-legacy-csv-dir> is the extracted "SR Legacy" CSV download from
https://fdc.nal.usda.gov/download-datasets (food_portion.csv is the only file read).

The output has two parts:
- srLegacyFoodsWithVolumePortions: SR Legacy foods with at least one cup, spoon or
  other volume portion. USDA search results don't include SR Legacy portions, so
  the ranking uses this list to put foods with a usable portion first.
- staples: the reviewed shared-default densities in
  backend/data/ingredient_defaults/densities.csv. A search that matches a staple's
  name lists that USDA food first. Rerun this script when that file changes.
"""
import csv
import json
import re
import sys

SR_DIR = sys.argv[1]
DEFAULTS = "backend/data/ingredient_defaults/densities.csv"
OUT = "pricing-service/Integrations/UsdaSearchData.json"

# Same names as VolumeMeasures in Integrations/UsdaPortionParser.cs.
MEASURES = [
    "milliliter", "millilitre", "ml", "milliliters", "millilitres",
    "liter", "liters", "litre", "litres", "l",
    "teaspoon", "teaspoons", "tsp", "tablespoon", "tablespoons", "tbsp", "tbs",
    "fluid ounce", "fluid ounces", "fl oz", "cup", "cups",
    "pint", "pints", "pt", "quart", "quarts", "qt", "gallon", "gallons", "gal",
]


def normalize(text):
    return re.sub(r"[^a-z0-9]+", " ", text.lower()).strip()


def is_volume(text):
    t = normalize(text)
    return any(t == m or t.startswith(m + " ") for m in MEASURES)


volume_foods = set()
with open(f"{SR_DIR}/food_portion.csv", encoding="utf-8", newline="") as f:
    for row in csv.DictReader(f):
        if is_volume(row["modifier"]) and float(row["amount"] or 0) > 0 and float(row["gram_weight"] or 0) > 0:
            volume_foods.add(int(row["fdc_id"]))

with open(DEFAULTS, encoding="utf-8", newline="") as f:
    staples = [
        {"name": r["ingredient"], "fdcId": int(r["fdc_id"]), "dataType": r["data_type"], "description": r["food_description"]}
        for r in csv.DictReader(f)
    ]

with open(OUT, "w", encoding="utf-8", newline="\n") as f:
    json.dump({"srLegacyFoodsWithVolumePortions": sorted(volume_foods), "staples": staples}, f, indent=1)
    f.write("\n")
print(f"{OUT}: {len(volume_foods)} SR Legacy foods with volume portions, {len(staples)} staples")
