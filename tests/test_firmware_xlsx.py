"""The Excel reader of the Firmware update upload, run from followup.js in a real headless Chrome. No network, invented data."""
import asyncio
import base64
import io
import re
from pathlib import Path

from openpyxl import Workbook
from playwright.async_api import async_playwright

ROOT = Path(__file__).resolve().parents[1]
I = [str(860000000000000 + n) for n in range(1, 6)]


def book(*sheets):
    wb = Workbook()
    wb.remove(wb.active)
    for n, rows in enumerate(sheets):
        ws = wb.create_sheet(f"s{n}")
        for row in rows:
            ws.append(row)
    out = io.BytesIO()
    wb.save(out)
    return base64.b64encode(out.getvalue()).decode()


async def main():
    source = (ROOT / "wwwroot" / "followup.js").read_text(encoding="utf-8")
    found = re.search(r"  // xlsx-start\n(.*?)  // xlsx-end", source, re.S)
    assert found, "followup.js has no Excel reader"
    async with async_playwright() as pw:
        browser = await pw.chromium.launch(channel="chrome", headless=True)
        page = await browser.new_page()
        await page.add_script_tag(content=found.group(1))

        async def read(data):
            return await page.evaluate("d => xlsxImeis(Uint8Array.from(atob(d), c => c.charCodeAt(0)))", data)

        got = await read(book([["S.No", "IMEI", "Vehicle"], [1, I[0], "TN01A1"], [2, int(I[1]), None], [3, "junk", "x"], [4, f" {I[2]} ", ""]]))
        assert got == "\n".join([I[0], I[1], "junk", I[2]]), ("IMEI column, text and number cells, heading dropped, bad entry kept", got)
        got = await read(book([[I[3]], [int(I[4])]], [[I[0]]]))
        assert got == "\n".join([I[3], I[4]]), ("no heading, first sheet only", got)
        assert await read(book([["name"], ["abc"]])) == "", "no IMEI column"
        await browser.close()


asyncio.run(main())
print("firmware xlsx: ok")
