"""Styled summary workbook with charts. The server sends the report JSON on stdin and reads the .xlsx from stdout.

Input: {"title": str, "sheets": [{"name": str, "rows": [[str, ...], ...]}]}; sheets whose names start with "_" hold
chart data and are hidden. Every value is written as text except chart-data numbers, so nothing is ever a formula.
"""
import io
import json
import sys

from openpyxl import Workbook
from openpyxl.cell import WriteOnlyCell
from openpyxl.utils import get_column_letter
from openpyxl.chart import BarChart, Reference
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side

HEADER_FILL = PatternFill("solid", fgColor="1F4E79")
HEADER_FONT = Font(bold=True, color="FFFFFF")
RED = PatternFill("solid", fgColor="F8D7DA")
GREEN = PatternFill("solid", fgColor="D4EDDA")
TOP_LINE = Border(top=Side(style="thin", color="808080"))
WRAP = Alignment(wrap_text=True, vertical="top")


def _cell(ws, value, fill=None, font=None, border=None, align=None):
    cell = WriteOnlyCell(ws, value)
    if isinstance(value, str):
        cell.data_type = "s"  # never a formula or number, whatever the text starts with
    if fill: cell.fill = fill
    if font: cell.font = font
    if border: cell.border = border
    if align: cell.alignment = align
    return cell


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


def _table(ws, rows):
    """Write-only rows: per-cell styles on 800k cells took 60 s in normal mode; streaming keeps a 31-day report fast."""
    for c in range(len(rows[0]) if rows else 0):
        width = max(min(60, len(r[c]) + 2) for r in rows if c < len(r))
        ws.column_dimensions[get_column_letter(c + 1)].width = max(width, 8)
    imei = rows[0].index("IMEI") if rows and "IMEI" in rows[0] else None
    for r, row in enumerate(rows):
        if r == 0:
            ws.append([_cell(ws, v, HEADER_FILL, HEADER_FONT, align=WRAP) for v in row])
            continue
        line = TOP_LINE if imei is not None and r > 1 and row[imei] != rows[r - 1][imei] else None
        # Plain strings are the fast path: openpyxl keeps a str as text unless it starts with "=", which gets a cell.
        styled = []
        for v in row:
            fill = _status_fill(v)
            styled.append(_cell(ws, v, fill, border=line) if line or fill or v.startswith("=") else v)
        ws.append(styled)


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
    wb = Workbook(write_only=True)
    sheets = {s["name"]: s["rows"] for s in data["sheets"]}
    ws = {name: wb.create_sheet(name) for name in sheets}
    if "Overview" in ws:
        specs = [("_events_by_time", "Offline / online events", False, False, "E2"),
                 ("_categories_now", "Devices per category now", True, False, "E20"),
                 ("_category_starts", "Category starts", False, True, "N2"),
                 ("_top_reasons", "Top reasons", True, False, "N20")]
        for name, title, horizontal, stacked, anchor in specs:
            if name in sheets:
                ws["Overview"].add_chart(_chart(title, ws[name], sheets[name], horizontal, stacked), anchor)
    for name, rows in sheets.items():
        sheet = ws[name]
        if name.startswith("_"):
            sheet.sheet_state = "hidden"
            for r, row in enumerate(rows):  # numbers stay numbers for the charts; any text stays text
                sheet.append([_cell(sheet, int(v) if r and c and v.lstrip("-").isdigit() else v) for c, v in enumerate(row)])
        elif name == "Overview":
            sheet.append([_cell(sheet, data["title"], font=Font(bold=True, size=14, color="1F4E79"))])
            sheet.append([])
            _table(sheet, rows)
        else:
            rows = _drop_empty_columns(rows)
            sheet.freeze_panes = "A2"
            if rows and rows[0]:
                sheet.auto_filter.ref = f"A1:{get_column_letter(len(rows[0]))}{max(len(rows), 1)}"
            _table(sheet, rows)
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
