"""Generates the W3 dataset (PoC-01 Track C, disposable, DEC-50).

100,000 rows of synthetic sales, deterministic for a given seed, so every
round reads the same file. Obviously fake data only.

Usage: python generate_dataset.py <out.csv> [--rows 100000] [--seed 2026]
"""

import argparse
import csv
import datetime
import random

REGIONS = ["north", "south", "east", "west", "center"]
PRODUCTS = [f"product-{i:02d}" for i in range(1, 41)]


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    ap.add_argument("--rows", type=int, default=100_000)
    ap.add_argument("--seed", type=int, default=2026)
    a = ap.parse_args()
    rng = random.Random(a.seed)
    start = datetime.date(2025, 1, 1)
    with open(a.out, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["id", "day", "region", "product", "qty", "price"])
        for i in range(1, a.rows + 1):
            day = start + datetime.timedelta(days=rng.randint(0, 364))
            w.writerow([i, day.isoformat(), rng.choice(REGIONS), rng.choice(PRODUCTS), rng.randint(1, 20), round(rng.uniform(1, 300), 2)])


if __name__ == "__main__":
    main()
