import csv
import sys
from openpyxl import load_workbook

source, target = sys.argv[1], sys.argv[2]
book = load_workbook(source, read_only=True, data_only=True)
sheet = book.active
rows = list(sheet.iter_rows(values_only=True))
if not rows:
    raise SystemExit(2)
with open(target, "w", newline="", encoding="utf-8-sig") as stream:
    writer = csv.writer(stream)
    for row in rows:
        writer.writerow(["" if value is None else str(value).strip() for value in row])
