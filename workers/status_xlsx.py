"""Status now workbook: TN's inactive report against today's readings, in soft colours with three charts.
The server sends JSON on stdin and reads the .xlsx from stdout (see StatusNow.Build in TnReport.cs). Values are written as text
or numbers, never formulas. No owner, address or mobile is ever in the input."""
import io
import json
import re
import sys

from openpyxl import Workbook
from openpyxl.chart import BarChart, DoughnutChart, Reference
from openpyxl.chart.series import DataPoint
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter

INK, BAND = "1F3A5F", "DCE9F5"
TONE = {"green": "DFF2E1", "amber": "FFF1D0", "red": "F9DADA", "grey": "ECEFF1"}
STRONG = {"green": "5BAE6B", "amber": "E8B84A", "red": "D9706E", "grey": "A9B4BC"}
fill = lambda c: PatternFill("solid", fgColor=c)
THIN = Side(style="thin", color="D5DEE6")
BOX = Border(left=THIN, right=THIN, top=THIN, bottom=THIN)
WRAP = Alignment(wrap_text=True, vertical="top")
MID = Alignment(horizontal="center", vertical="center", wrap_text=True)
INT = re.compile(r"^\d{1,15}$")


def tone_of(v):
    v = str(v)
    if v in ("Inactive", "Not live on either", "Still inactive") or v.startswith(("TN Inactive", "APM Inactive")):
        return "red"
    if v in ("Active", "Live on both", "Back live"):
        return "green"
    if v in ("Live on APM only", "Live on TN only") or " · Updated" in v:
        return "amber"
    if v in ("Not checked yet", "Unknown", "Not in the app"):
        return "grey"
    return None


def title(ws, text, sub, width):
    ws.merge_cells(start_row=1, start_column=1, end_row=1, end_column=max(width, 2))
    ws["A1"] = text
    ws["A1"].font = Font(bold=True, size=16, color=INK)
    ws["A1"].fill = fill(BAND)
    ws["A1"].alignment = Alignment(vertical="center", indent=1)
    ws.row_dimensions[1].height = 30
    ws["A2"] = sub
    ws["A2"].font = Font(italic=True, color="5A6B7B")
    ws.sheet_view.showGridLines = False


def sheet_table(ws, rows, first_row=4, freeze_col="A"):
    """Header band, soft status colours, fitted widths, frozen header, filter."""
    for c, h in enumerate(rows[0], 1):
        cell = ws.cell(first_row - 1, c, h)
        cell.font, cell.fill, cell.alignment, cell.border = Font(bold=True, color=INK), fill(BAND), MID, BOX
    for r, row in enumerate(rows[1:], first_row):
        for c, v in enumerate(row, 1):
            if INT.match(v):
                cell = ws.cell(r, c, int(v)); cell.number_format = "0"; cell.alignment = Alignment(horizontal="left", vertical="top")
            else:
                cell = ws.cell(r, c, v); cell.data_type = "s"; cell.alignment = WRAP  # never a formula, whatever the text starts with
            cell.border = BOX
            t = tone_of(v)
            if t:
                cell.fill = fill(TONE[t])
    for c in range(len(rows[0])):
        longest = max((max((len(x) for x in str(r[c]).split("\n")), default=0) for r in rows[:200] if c < len(r)), default=8)
        ws.column_dimensions[get_column_letter(c + 1)].width = max(10, min(42, longest + 3))
    ws.row_dimensions[first_row - 1].height = 34
    ws.freeze_panes = f"{freeze_col}{first_row}"
    ws.auto_filter.ref = f"A{first_row - 1}:{get_column_letter(len(rows[0]))}{first_row - 1 + max(len(rows) - 1, 1)}"


def build(d):
    wb = Workbook()
    s = wb.active
    s.title = "Summary"
    if d.get("report") is None:
        title(s, d["title"], "Generated (IST): " + d["generated"], 6)
        s["A4"] = d.get("message", "")
        s["A4"].alignment = WRAP
        s.column_dimensions["A"].width = 100
        return wb
    rp = d["report"]
    title(s, d["title"], "Generated (IST): " + d["generated"] + "   ·   TN refreshed its report: " + rp["refreshed"] + "   ·   We last checked: " + rp["checked_"]
          + ("   ·   Silent for at least " + rp["hours"] + " h" if rp["hours"] else ""), 7)
    for col, w in zip("ABCDEFG", (40, 17, 17, 17, 19, 17, 12)):
        s.column_dimensions[col].width = w

    # Four big numbers
    r = 4
    s.row_dimensions[r].height = 22
    s.row_dimensions[r + 1].height = 34
    for i, (label, num, tone) in enumerate(d["cards"]):
        c = 1 + i  # one card per column A..D
        a, b = s.cell(r, c, label), s.cell(r + 1, c, int(num))
        for x in (a, b):
            x.fill, x.alignment, x.border = fill(TONE[tone]), MID, BOX
        a.font, b.font = Font(size=9, color="44546A"), Font(bold=True, size=20, color=INK)
        b.number_format = "#,##0"

    # Five boxes
    r = 7
    for c, h in enumerate(("Of TN's report, where each device stands today", "Devices", "Share"), 1):
        x = s.cell(r, c, h); x.font, x.fill, x.alignment, x.border = Font(bold=True, color=INK), fill(BAND), MID, BOX
    total = sum(int(b[1]) for b in d["boxes"]) or 1
    for i, (name, n, tone) in enumerate(d["boxes"], r + 1):
        for c, v in enumerate((name, int(n), int(n) / total), 1):
            x = s.cell(i, c, v); x.fill, x.border = fill(TONE[tone]), BOX
            x.number_format = "0.0%" if c == 3 else "#,##0"
            x.alignment = Alignment(horizontal="left" if c == 1 else "center")
    box_first, box_last = r + 1, r + len(d["boxes"])

    # The two category tables
    r = box_last + 2
    pos = {}
    for m in d["matrices"]:
        s.cell(r, 1, m["title"]).font = Font(bold=True, size=12, color=INK)
        r += 1
        for c, h in enumerate(["Category"] + d["boxHead"] + ["Total"], 1):
            x = s.cell(r, c, h); x.font, x.fill, x.alignment, x.border = Font(bold=True, color=INK), fill(BAND), MID, BOX
        s.row_dimensions[r].height = 32
        first = r + 1
        for row in m["rows"]:
            r += 1
            for c, v in enumerate(row, 1):
                x = s.cell(r, c, int(v) if c > 1 else v); x.border = BOX
                x.alignment = Alignment(horizontal="left" if c == 1 else "center")
                if 1 < c < 7 and int(v) > 0:
                    x.fill = fill(TONE[d["boxTone"][c - 2]])
                if c == 7:
                    x.font = Font(bold=True)
        pos[m["title"]] = {row[0]: first + i for i, row in enumerate(m["rows"])}
        r += 2
    if rp.get("note"):
        s.cell(r, 1, "Note: " + rp["note"]).font = Font(italic=True, color="9A6B00")

    # Helper sheet for the category chart: started-in against now-in, same category list
    h = wb.create_sheet("_chart")
    h.sheet_state = "hidden"
    h.append(["Category", "Started in", "In now"])
    started, now = ({row[0]: int(row[6]) for row in m["rows"]} for m in d["matrices"])
    for cat in sorted(set(started) | set(now)):
        h.append([cat, started.get(cat, 0), now.get(cat, 0)])

    def colour(chart, colours):
        for ser, col in zip(chart.series, colours):
            ser.graphicalProperties.solidFill = col
            ser.graphicalProperties.line.solidFill = col

    pie = DoughnutChart()
    pie.title, pie.holeSize, pie.height, pie.width = "Where TN's inactive devices stand today", 55, 8.5, 14
    pie.add_data(Reference(s, min_col=2, min_row=box_first - 1, max_row=box_last), titles_from_data=True)
    pie.set_categories(Reference(s, min_col=1, min_row=box_first, max_row=box_last))
    for i, b in enumerate(d["boxes"]):
        pt = DataPoint(idx=i); pt.graphicalProperties.solidFill = STRONG[b[2]]; pie.series[0].dPt.append(pt)
    pie.legend.position = "r"
    s.add_chart(pie, "I4")

    bars = BarChart()
    bars.type, bars.title, bars.height, bars.width = "col", "Started in a category vs in it now", 8.5, 14
    bars.add_data(Reference(h, min_col=2, max_col=3, min_row=1, max_row=h.max_row), titles_from_data=True)
    bars.set_categories(Reference(h, min_col=1, min_row=2, max_row=h.max_row))
    colour(bars, ("9DC3E6", "F4B183"))
    bars.legend.position = "b"
    bars.x_axis.delete = bars.y_axis.delete = False
    s.add_chart(bars, "I22")

    box = BarChart()
    box.type, box.title, box.height, box.width = "bar", "Devices in TN's report by box", 8.5, 14
    box.add_data(Reference(s, min_col=2, min_row=box_first - 1, max_row=box_last), titles_from_data=True)
    box.set_categories(Reference(s, min_col=1, min_row=box_first, max_row=box_last))
    for i, b in enumerate(d["boxes"]):
        pt = DataPoint(idx=i); pt.graphicalProperties.solidFill = STRONG[b[2]]; box.series[0].dPt.append(pt)
    box.legend = None
    box.x_axis.delete = box.y_axis.delete = False
    s.add_chart(box, "I40")

    dev = wb.create_sheet("TN inactive devices")
    title(dev, "TN inactive report: devices", "One row per device in TN's report, with today's readings. Filter any column.", len(d["devices"][0]))
    sheet_table(dev, d["devices"], freeze_col="C")
    if d.get("timeline"):
        tl = wb.create_sheet("TN report timeline")
        title(tl, "TN report timeline", "Each full TN pass since TN refreshed its report: Start, Retained or Updated, with the category it ended in.", len(d["timeline"][0]))
        sheet_table(tl, d["timeline"], freeze_col="C")
    return wb


if __name__ == "__main__":
    data = json.loads(sys.stdin.buffer.read().decode("utf8"))
    buf = io.BytesIO()
    build(data).save(buf)
    sys.stdout.buffer.write(buf.getvalue())
