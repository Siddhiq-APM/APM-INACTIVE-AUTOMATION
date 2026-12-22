"""workers/report_xlsx.py: styled workbook with charts from the server's report JSON (reports design, 13 Dec)."""
import datetime, io, os, sys
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "workers"))
import openpyxl
import report_xlsx

A, B = "861329084271502", "861329084271503"
VISIBLE = ["Summary", "Device timeline", "Devices", "Category summary", "Category changes", "Offline events", "Online events", "Currently offline"]
HIDDEN = ["_events_by_time", "_categories_now", "_category_starts", "_top_reasons"]
CODES = ["A1", "A2", "A3", "B1", "B2", "B3", "B4", "B5", "B6"]

def sample(empty=False):
    def rows(header, *data): return [header] + ([] if empty else [list(r) for r in data])
    return {"title": "APM Inactive Automation report, 13 Dec 2026", "sheets": [
        {"name": "Summary", "rows": [["Summary", "TN server", "APM server"], ["Active now", "1", "2"], ["Newest data received (IST)", "13 Dec 2026 10:00", ""], ["Period", "13 Dec 2026", ""]]},
        {"name": "Device timeline", "rows": rows(["IMEI", "TN last data (IST)", "Cause (now)", "Loop 1\n13-12-2026 10:00", "Loop 2\n13-12-2026 10:40", "Final category", "Final status"],
            [A, "12-10-2026 12:24:32", "TN not receiving", "B4 · Start", "A1 · Updated\nAPM live", "A1 APM live, TN not live", "TN Inactive · APM Active"],
            [B, "", "No data anywhere", "B4 · Start", "B4 · Retained", "A1 APM live, TN not live", "TN Inactive · APM Inactive"],
            ["861329081155377", "", "No issue now", "None · Start", "None · Retained", "None", "TN Active · APM Active"])},
        {"name": "Devices", "rows": rows(["IMEI", "Vehicle", "TN now", "APM now", "Times offline TN", "Main power (V)", "TN last data date", "TN last data time (IST)"], [A, "", "Inactive", "Active", "3", "12.6", "12-10-2026", "12:24:32"], [B, "", "Active", "Active", "0", "", "", ""])},
        {"name": "Category summary", "rows": [["Code", "Devices now"]] + [[c, "0"] for c in CODES]},
        {"name": "Category changes", "rows": rows(["Time (IST)", "IMEI", "Vehicle", "Why"], ["13 Dec 2026 10:00", A, "", "=1+1"], ["13 Dec 2026 11:00", A, "", "-80 dBm"], ["13 Dec 2026 09:00", B, "", "x"])},
        {"name": "Offline events", "rows": rows(["Time detected (IST)", "IMEI", "Vehicle"], ["13 Dec 2026 10:00", A, ""])},
        {"name": "Online events", "rows": rows(["Time detected (IST)", "IMEI", "Vehicle"])},
        {"name": "Currently offline", "rows": rows(["IMEI", "Vehicle", "Server"], [A, "", "TN"])},
        {"name": "_events_by_time", "rows": [["Time", "TN offline", "APM offline", "TN online", "APM online"]] + [[f"{h:02}:00", "1" if h == 10 and not empty else "0", "0", "0", "0"] for h in range(24)]},
        {"name": "_categories_now", "rows": [["Code", "Devices"]] + [[c, "0"] for c in CODES]},
        {"name": "_category_starts", "rows": [["Time"] + CODES] + [[f"{h:02}:00"] + ["0"] * 8 for h in range(24)]},
        {"name": "_top_reasons", "rows": rows(["Reason", "Count"], ["No data", "3"], ["=cmd", "1"])},
    ]}

wb = openpyxl.load_workbook(io.BytesIO(report_xlsx.build(sample())))
assert wb.sheetnames == VISIBLE + HIDDEN, wb.sheetnames
assert all(wb[n].sheet_state == "hidden" for n in HIDDEN) and all(wb[n].sheet_state == "visible" for n in VISIBLE), "chart data hidden"
assert len(wb["Summary"]._charts) == 4, len(wb["Summary"]._charts)
for n in VISIBLE[1:]:
    assert wb[n].freeze_panes == ("B2" if n == "Device timeline" else "A2"), (n, wb[n].freeze_panes)
    assert wb[n].auto_filter.ref, n
ch = wb["Category changes"]
hdr = [c.value for c in ch[1]]
why = hdr.index("Why") + 1
assert "Vehicle" not in hdr, "all-empty column dropped"
imei = ch.cell(2, hdr.index("IMEI") + 1)
assert imei.value == int(A) and imei.number_format == "0", "IMEI is a whole number shown in full (no 'number stored as text' warning)"
t = ch.cell(2, 1)
assert t.value == datetime.datetime(2026, 12, 13, 10, 0) and t.number_format == "dd mmm yyyy hh:mm", "times are real dates"
_tl = wb["Device timeline"]
assert _tl.cell(2, 3).fill.fgColor.rgb.endswith("FFF3CD") and _tl.cell(3, 3).fill.fgColor.rgb.endswith("F8D7DA"), "cause colours"
assert _tl.cell(2, 5).fill.fgColor.rgb.endswith("FFF3CD") and _tl.cell(3, 5).fill.fgColor.rgb in ("00000000", None), "updated loop amber, retained plain"
assert [_tl.cell(r, 7).fill.fgColor.rgb[-6:] for r in (2, 3, 4)] == ["FFF3CD", "F8D7DA", "D4EDDA"], "final status: one off amber, both off red, both on green"
assert _tl.cell(4, 1).border.top.style == "thin" and _tl.cell(3, 1).border.top.style is None, "a line between final-category groups only"
_ts = _tl.cell(2, 2)
assert _ts.value == datetime.datetime(2026, 10, 12, 12, 24, 32) and _ts.number_format == "dd-mm-yyyy hh:mm:ss", ("date and time in one real cell", _ts.value, _ts.number_format)
assert _tl.freeze_panes == "B2", "IMEI column and header stay in view"
assert wb["Summary"].cell(3, 2).value == "TN server", "summary: TN and APM columns"
_dv = wb["Devices"]; _h = [c.value for c in _dv[1]]
_d, _tm = _dv.cell(2, _h.index("TN last data date") + 1), _dv.cell(2, _h.index("TN last data time (IST)") + 1)
assert _d.value == datetime.datetime(2026, 10, 12) and _d.number_format == "dd-mm-yyyy", ("separate date column is a real date", _d.value, _d.number_format)
assert _tm.value == datetime.time(12, 24, 32) and _tm.number_format == "hh:mm:ss", ("separate time column is a real time", _tm.value, _tm.number_format)
assert wb["Devices"].cell(2, 4).value == 3 and wb["Devices"].cell(2, 5).value == 12.6, "counts and volts are numbers"
assert ch.cell(2, why).alignment.wrap_text and ch.cell(2, why).alignment.vertical == "top", "long text wraps, rows align at the top"
assert ch.cell(2, why).value == "=1+1" and ch.cell(2, why).data_type == "s", "formula-looking text stays text"
assert ch.cell(3, why).value == "-80 dBm" and ch.cell(3, why).data_type == "s", "minus text stays text"
assert ch.cell(4, 1).border.top.style == "thin" and ch.cell(3, 1).border.top.style != "thin", "line where the IMEI changes"
assert wb["Devices"].cell(3, 1).border.top.style != "thin", "no IMEI lines on one-row-per-IMEI sheets"
assert wb["Devices"].cell(2, 4).alignment.horizontal == "center", "numbers centred"
assert wb["_events_by_time"].cell(12, 2).value == 1, "chart numbers are numbers"
assert wb["_top_reasons"].cell(3, 1).value == "=cmd" and wb["_top_reasons"].cell(3, 1).data_type == "s", "chart labels never become formulas"
assert wb["Devices"].cell(2, [c.value for c in wb["Devices"][1]].index("TN now") + 1).fill.fgColor.rgb.endswith("F8D7DA"), "Inactive red"
assert wb["Summary"].cell(1, 1).value.startswith("APM Inactive Automation report"), "title on top"
assert wb["Summary"].column_dimensions["A"].width >= 19, "Summary labels not squeezed"
assert all(c.x_axis.delete is False and c.y_axis.delete is False for c in wb["Summary"]._charts), "charts show their axes"

wb = openpyxl.load_workbook(io.BytesIO(report_xlsx.build(sample(empty=True))))
assert len(wb["Summary"]._charts) == 4 and wb["Online events"].max_row == 1, "empty period still builds"
print("REPORT XLSX OK")
