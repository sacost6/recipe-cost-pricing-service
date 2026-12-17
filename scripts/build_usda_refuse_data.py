"""Build Integrations/UsdaRefuseData.json: USDA refuse percentages by NDB number.

usage (from the repository root):
    python -I pricing-service/scripts/build_usda_refuse_data.py <sr28-dir>

<sr28-dir> is the extracted SR28 ASCII download
(https://www.ars.usda.gov/ARSUserFiles/80400535/DATA/SR/sr28/dnload/sr28asc.zip).
FOOD_DES.txt is the only file read. FoodData Central's API returns each SR Legacy
food's ndbNumber, so the service joins the two directly.

Refuse is the share of a food as bought that isn't eaten (peel, seeds, bones), with
USDA's description of what it is. Only foods with refuse above 0 are written; any
other food has 0. SR28 hasn't changed since 2018, so this rarely needs rebuilding.
"""
import json
import os
import sys

SR28_DIR = sys.argv[1]
OUT = "pricing-service/Integrations/UsdaRefuseData.json"


def fields(line):
    """FOOD_DES.txt is '^'-separated, with text fields wrapped in '~'."""
    return [value.strip("~") for value in line.rstrip("\r\n").split("^")]


foods = {}
total = 0
with open(os.path.join(SR28_DIR, "FOOD_DES.txt"), encoding="latin-1") as source:
    for line in source:
        row = fields(line)
        total += 1
        ndb_number, refuse, description = row[0], row[8], row[7]
        if not refuse or float(refuse) <= 0:
            continue
        percent = float(refuse)
        foods[str(int(ndb_number))] = [
            int(percent) if percent.is_integer() else percent,
            description.strip(),
        ]

with open(OUT, "w", encoding="utf-8", newline="\n") as out:
    json.dump(
        {
            "source": "USDA National Nutrient Database for Standard Reference, Release 28 (FOOD_DES.txt)",
            "foods": dict(sorted(foods.items(), key=lambda item: int(item[0]))),
        },
        out,
        ensure_ascii=False,
        separators=(",", ":"),
    )
    out.write("\n")

print(f"{len(foods)} of {total} foods have refuse; wrote {OUT}")
