"""Styled summary workbook with charts. The server sends the report JSON on stdin and reads the .xlsx from stdout.

Input: {"title": str, "sheets": [{"name": str, "rows": [[str, ...], ...]}]}; sheets whose names start with "_" hold
chart data and are hidden. Every value is written as text except chart-data numbers, so nothing is ever a formula.
"""
import datetime
import io
import re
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
AMBER = PatternFill("solid", fgColor="FFF3CD")
# The dashboard's causes, coloured the same way: a server not receiving is amber, the device itself red.
CAUSE_FILL = {"TN not receiving": AMBER, "APM not receiving": AMBER, "No data anywhere": RED, "Power cut": RED,
              "Weak signal": AMBER, "No GPS": AMBER, "Battery low": AMBER, "No issue now": GREEN}
TOP_LINE = Border(top=Side(style="thin", color="808080"))
WRAP = Alignment(wrap_text=True, vertical="top")
TOP_WRAP = WRAP
CENTER = Alignment(horizontal="center", vertical="top")  # numbers and times: centred so they don't run into the next column


INT = re.compile(r"^\d{1,15}$")  # 15 digits (an IMEI) is still exact in Excel
DEC = re.compile(r"^-?\d{1,9}\.\d+$")
WHEN = re.compile(r"^\d\d [A-Z][a-z]{2} \d{4} \d\d:\d\d$")  # the server's "13 Dec 2026 18:11" (IST)
STAMP = re.compile(r"^\d\d-\d\d-\d{4} \d\d:\d\d:\d\d$")  # last data, date and time together: "12-10-2026 12:24:32"
DAY = re.compile(r"^\d\d-\d\d-\d{4}$")    # separate date column: "12-10-2026"
CLOCK = re.compile(r"^\d\d:\d\d:\d\d$")  # separate time column: "12:24:32" (chart labels "10:00" have no seconds)


def _typed(value):
    """Numbers and times become real Excel values (sortable, right-aligned, no 'number stored as text' warnings)."""
    if INT.match(value):
        return int(value), "0"
    if DEC.match(value):
        return float(value), "0.0#"
    if WHEN.match(value):
        return datetime.datetime.strptime(value, "%d %b %Y %H:%M"), "dd mmm yyyy hh:mm"
    if STAMP.match(value):
        return datetime.datetime.strptime(value, "%d-%m-%Y %H:%M:%S"), "dd-mm-yyyy hh:mm:ss"
    if DAY.match(value):
        return datetime.datetime.strptime(value, "%d-%m-%Y"), "dd-mm-yyyy"
    if CLOCK.match(value):
        return datetime.datetime.strptime(value, "%H:%M:%S").time(), "hh:mm:ss"
    return value, None


def _cell(ws, value, fill=None, font=None, border=None, align=None, fmt=None):
    cell = WriteOnlyCell(ws, value)
    if isinstance(value, str):
        cell.data_type = "s"  # never a formula, whatever the text starts with
    if fmt: cell.number_format = fmt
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
    if value.startswith("TN ") and " · APM " in value:  # final status, e.g. "TN Inactive · APM Active"
        off = value.count("Inactive")
        return RED if off == 2 else AMBER if off == 1 else GREEN if value.count("Active") == 2 else None
    if " · Updated" in value:  # a loop where the category changed
        return AMBER
    if value == "Inactive" or value.startswith(("TN Inactive", "APM Inactive")):
        return RED
    if value == "Active":
        return GREEN
    return CAUSE_FILL.get(value)


def _widths(ws, rows):
    """Write-only mode: widths must be set before the first row is written."""
    for c in range(len(rows[0]) if rows else 0):
        width = max(min(60, max((len(line) for line in r[c].split("\n")), default=0) + 2) for r in rows if c < len(r))
        ws.column_dimensions[get_column_letter(c + 1)].width = max(width, 8)


def _table(ws, rows):
    """Write-only rows: per-cell styles on 800k cells took 60 s in normal mode; streaming keeps a 31-day report fast."""
    imei = rows[0].index("IMEI") if rows and "IMEI" in rows[0] else None
    if imei is not None and len({r[imei] for r in rows[1:]}) == len(rows) - 1:
        imei = None  # one row per IMEI: a line under every row is just noise
    if rows and "Final category" in rows[0]:
        imei = rows[0].index("Final category")  # device timeline: a line between final-category groups instead
    for r, row in enumerate(rows):
        if r == 0:
            ws.append([_cell(ws, v, HEADER_FILL, HEADER_FONT, align=WRAP) for v in row])
            continue
        line = TOP_LINE if imei is not None and r > 1 and row[imei] != rows[r - 1][imei] else None
        # Plain strings are the fast path: openpyxl keeps a str as text unless it starts with "=", which gets a cell.
        cells = []
        for v in row:
            value, fmt = _typed(v)
            cells.append(_cell(ws, value, _status_fill(v), border=line, align=CENTER if fmt else TOP_WRAP, fmt=fmt))
        ws.append(cells)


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
    else:
        chart.legend.position, chart.legend.overlay = "b", False  # below the plot, not over the bars or labels
    chart.x_axis.delete = chart.y_axis.delete = False  # current Excel hides openpyxl axes (no labels) unless told not to
    return chart


def build(data: dict) -> bytes:
    wb = Workbook(write_only=True)
    sheets = {s["name"]: s["rows"] for s in data["sheets"]}
    ws = {name: wb.create_sheet(name) for name in sheets}
    if "Summary" in ws:
        specs = [("_events_by_time", "Offline / online events", False, False),
                 ("_categories_now", "Devices per category now", True, False),
                 ("_category_starts", "Category starts", False, True),
                 ("_top_reasons", "Top reasons", True, False)]
        present = [s for s in specs if s[0] in sheets]  # the category report has only the two category charts
        for (name, title, horizontal, stacked), anchor in zip(present, ["E3", "N3", "E21", "N21"]):
            ws["Summary"].add_chart(_chart(title, ws[name], sheets[name], horizontal, stacked), anchor)
    for name, rows in sheets.items():
        sheet = ws[name]
        if name.startswith("_"):
            sheet.sheet_state = "hidden"
            for r, row in enumerate(rows):  # numbers stay numbers for the charts; any text stays text
                sheet.append([_cell(sheet, int(v) if r and c and v.lstrip("-").isdigit() else v) for c, v in enumerate(row)])
        elif name == "Summary":
            _widths(sheet, rows)
            sheet.append([_cell(sheet, data["title"], font=Font(bold=True, size=14, color="1F4E79"))])
            sheet.append([])
            _table(sheet, rows)
        else:
            rows = _drop_empty_columns(rows)
            sheet.freeze_panes = "B2" if name == "Device timeline" else "A2"
            if rows and rows[0]:
                sheet.auto_filter.ref = f"A1:{get_column_letter(len(rows[0]))}{max(len(rows), 1)}"
            _widths(sheet, rows)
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
