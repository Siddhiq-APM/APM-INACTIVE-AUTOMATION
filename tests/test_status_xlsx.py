"""Status now workbook writer: three sheets, three charts, soft colours, nothing that looks like a formula."""
import io, json, subprocess, sys
from openpyxl import load_workbook

bh = ["Live on both", "Live on APM only", "Live on TN only", "Not live on either", "Not checked yet"]
d = {"title": "TN inactive report: status now", "generated": "2026-12-23 19:00 IST", "message": None,
     "report": {"refreshed": "2026-12-23 09:00", "checked_": "2026-12-23 18:50", "hours": "24", "stale": False, "note": ""},
     "cards": [["Inactive in TN's report", "4", "red"], ["Back live since TN's refresh", "1", "green"], ["Still inactive", "3", "red"], ["Went quiet after TN's refresh", "0", "amber"]],
     "boxes": [["Live on both", 1, "green"], ["Live on APM only", 1, "amber"], ["Live on TN only", 0, "amber"], ["Not live on either", 2, "red"], ["Not checked yet", 0, "grey"]],
     "boxHead": bh, "boxTone": ["green", "amber", "amber", "red", "grey"],
     "matrices": [{"title": "By the category it started in", "rows": [["A1 No data", "1", "1", "0", "2", "0", "4"]]},
                  {"title": "By the category it is in now", "rows": [["None", "1", "1", "0", "2", "0", "4"]]}],
     "devices": [["IMEI", "Vehicle number", "Result"], ["861234567890123", "=cmd()", "Still inactive"]],
     "timeline": [["IMEI", "Loop 1\n23-12-2026 10:00"], ["861234567890123", "A1 · Start"]]}


def run(data):
    p = subprocess.run([sys.executable, "workers/status_xlsx.py"], input=json.dumps(data).encode(), capture_output=True)
    assert p.returncode == 0, p.stderr.decode()
    return load_workbook(io.BytesIO(p.stdout))


wb = run(d)
assert [s.title for s in wb.worksheets if s.sheet_state == "visible"] == ["Summary", "TN inactive devices", "TN report timeline"], wb.sheetnames
assert len(wb["Summary"]._charts) == 3, "doughnut, started-vs-now bars, box bars"
assert wb["TN inactive devices"].freeze_panes == "C4" and wb["TN inactive devices"].auto_filter.ref
assert wb["TN inactive devices"]["B4"].data_type == "s", "a value starting with = stays text"
d["report"] = None; d["message"] = "TN's report has not been read yet."
assert run(d)["Summary"]["A4"].value.startswith("TN's report"), "no report: a plain message"
print("STATUS XLSX OK")
