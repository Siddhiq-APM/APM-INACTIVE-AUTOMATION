"""Styled summary workbook with charts. The server sends the report JSON on stdin and reads the .xlsx from stdout.

Input: {"title": str, "sheets": [{"name": str, "rows": [[str, ...], ...]}]}; sheets whose names start with "_" hold
chart data and are hidden. Every value is written as text except chart-data numbers, so nothing is ever a formula.
"""
import io
import json
import sys

from openpyxl import Workbook
from openpyxl.chart import BarChart, Reference
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side

HEADER_FILL = PatternFill("solid", fgColor="1F4E79")
HEADER_FONT = Font(bold=True, color="FFFFFF")
RED = PatternFill("solid", fgColor="F8D7DA")
GREEN = PatternFill("solid", fgColor="D4EDDA")
TOP_LINE = Border(top=Side(style="thin", color="808080"))
WRAP = Alignment(wrap_text=True, vertical="top")


def _text(cell, value):
    cell.value = value
    cell.data_type = "s"  # never a formula or number, whatever the text starts with


def _drop_empty_columns(rows):
    """Drops columns that are blank in every data row (e.g. Vehicle before any import fills it)."""
    if len(rows) < 2:
        return rows
    keep = [i for i in range(len(rows[0])) if any(i < len(r) and r[i] != "" for r in rows[1:])]
    return [[r[i] if i < len(r) else "" for i in keep] for r in rows]


def _status_fill(value):
    if value == "Inactive" or value.startswith(("TN Inactive", "APM Inactive")):
        return RED
    if value == "Active":
        return GREEN
    return None


def _table(ws, rows, first_row=1):
    imei = rows[0].index("IMEI") if rows and "IMEI" in rows[0] else None
    widths = {}
    for r, row in enumerate(rows):
        for c, value in enumerate(row):
            cell = ws.cell(first_row + r, c + 1)
            _text(cell, value)
            cell.alignment = WRAP
            if r == 0:
                cell.fill, cell.font = HEADER_FILL, HEADER_FONT
            elif (fill := _status_fill(value)) is not None:
                cell.fill = fill
            widths[c] = max(widths.get(c, 0), min(60, len(value) + 2))
        if imei is not None and r > 1 and row[imei] != rows[r - 1][imei]:
            for c in range(len(row)):
                ws.cell(first_row + r, c + 1).border = TOP_LINE
    for c, w in widths.items():
        ws.column_dimensions[ws.cell(1, c + 1).column_letter].width = max(w, 8)


def _chart(title, data_ws, rows, horizontal=False, stacked=False):
    chart = BarChart()
    chart.type = "bar" if horizontal else "col"
    chart.title, chart.height, chart.width = title, 8, 16
    if stacked:
        chart.grouping, chart.overlap = "stacked", 100
    last = max(len(rows), 2)
    chart.add_data(Reference(data_ws, min_col=2, max_col=max(len(rows[0]), 2), min_row=1, max_row=last), titles_from_data=True)
    chart.set_categories(Reference(data_ws, min_col=1, min_row=2, max_row=last))
    if len(rows[0]) == 2:
        chart.legend = None
    return chart


def build(data: dict) -> bytes:
    wb = Workbook()
    wb.remove(wb.active)
    sheets = {s["name"]: s["rows"] for s in data["sheets"]}
    for name, rows in sheets.items():
        ws = wb.create_sheet(name)
        if name.startswith("_"):
            ws.sheet_state = "hidden"
            for r, row in enumerate(rows):
                for c, value in enumerate(row):
                    ws.cell(r + 1, c + 1).value = int(value) if r and c and value.lstrip("-").isdigit() else value
            continue
        if name == "Overview":
            ws.cell(1, 1).value = data["title"]
            ws.cell(1, 1).font = Font(bold=True, size=14, color="1F4E79")
            _table(ws, rows, first_row=3)
            continue
        rows = _drop_empty_columns(rows)
        _table(ws, rows)
        ws.freeze_panes = "A2"
        if rows and rows[0]:
            ws.auto_filter.ref = f"A1:{ws.cell(max(len(rows), 1), len(rows[0])).coordinate}"

    overview = wb["Overview"]
    specs = [("_events_by_time", "Offline / online events", False, False, "E2"),
             ("_categories_now", "Devices per category now", True, False, "E20"),
             ("_category_starts", "Category starts", False, True, "N2"),
             ("_top_reasons", "Top reasons", True, False, "N20")]
    for name, title, horizontal, stacked, anchor in specs:
        if name in sheets:
            overview.add_chart(_chart(title, wb[name], sheets[name], horizontal, stacked), anchor)
    out = io.BytesIO()
    wb.save(out)
    return out.getvalue()


def main() -> int:
    try:
        payload = build(json.loads(sys.stdin.buffer.read().decode("utf-8")))
    except Exception as e:  # the server falls back to the plain workbook and shows this line
        print(f"{type(e).__name__}: {e}", file=sys.stderr)
        return 1
    sys.stdout.buffer.write(payload)
    sys.stdout.buffer.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main())
