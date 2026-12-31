"""Throwaway mockup generator (static HTML using the app's own stylesheet). Reply texts are invented."""
import pathlib
here = pathlib.Path(__file__).parent

CSS = """
.bar{height:8px;border-radius:8px;background:#e5ece8;overflow:hidden;min-width:150px}.bar i{display:block;height:100%;background:#17805a}
.bar.bad i{background:#c2413a}.bar.warn i{background:#b7791f}.bar.run i{background:#2f6fb3}
.stage{font-size:11px;color:#64746d;margin-top:4px}.reply{font:11px/1.55 Consolas,monospace;background:#fdf3f2;border:1px solid #f0cfcc;border-radius:8px;padding:8px 10px;margin:0;white-space:pre;color:#7c2a25}
.reply.okr{background:#eff8f3;border-color:#cde7da;color:#14513a}
.seg{display:inline-flex;border:1px solid #cfd9d3;border-radius:9px;overflow:hidden}.seg span{padding:7px 14px;font-size:12px;background:#fff}.seg span.on{background:#17805a;color:#fff;font-weight:700}
.row{display:flex;gap:18px;align-items:flex-end;flex-wrap:wrap}.row .f{display:flex;flex-direction:column;gap:6px;font-size:11px;font-weight:700;color:#64746d}
.grow{flex:1}.chips{display:flex;gap:6px;flex-wrap:wrap}.chip{border:1px solid #cfd9d3;background:#fff;border-radius:20px;padding:5px 12px;font-size:12px}.chip.on{background:#14261f;color:#fff}
.steps{display:flex;gap:0;margin-bottom:18px}.steps div{flex:1;padding:12px 16px;background:#fff;border:1px solid #e2e8e4;font-size:13px;color:#64746d}.steps div.done{color:#17805a}.steps div.on{background:#17805a;color:#fff;font-weight:700}
.split{display:grid;grid-template-columns:420px 1fr;gap:18px}.li{padding:12px 16px;border-bottom:1px solid #e2e8e4;font-size:12px}.li.sel{background:#e8f5ee;box-shadow:inset 3px 0 0 #17805a}.li .top{display:flex;justify-content:space-between;margin-bottom:7px}
.tl{list-style:none;margin:0;padding:0}.tl li{border-left:2px solid #d5e0da;padding:0 0 16px 16px;font-size:12px;position:relative}.tl li::before{content:'';position:absolute;left:-6px;top:3px;width:8px;height:8px;border-radius:50%;background:#17805a;border:1px solid #fff}.tl li.bad::before{background:#c2413a}.tl small{display:block;color:#64746d;margin-bottom:4px}
td{vertical-align:top}table.compact td,table.compact th{padding:10px 12px}
"""

def shell(title, body):
    nav = "".join(f'<button class="nav-item{" active" if n=="Firmware update" else ""}"><span>{i}</span> {n}</button>' for i, n in
                  [("✔","My work"),("☷","Tracker"),("☰","Team"),("≡","Follow-up report"),("›","Send command"),("⇪","Firmware update"),("?","SOP guide")])
    return f'''<!doctype html><html><head><meta charset="utf-8"><title>{title}</title><link rel="stylesheet" href="../../../../wwwroot/styles.css"><style>{CSS}</style></head><body>
<aside class="sidebar"><a class="brand"><span class="brand-mark"></span><span>APM<span class="brand-sub">INACTIVE AUTOMATION</span></span></a><div class="nav-label">FOLLOW-UP</div><nav>{nav}</nav></aside>
<div class="shell"><header class="topbar"><span>Workspace <span class="slash">/</span> <strong>Firmware update</strong></span><div>Team lead · lead's phone connected</div></header><main id="content">{body}</main></div></body></html>'''

def head(sub, right=""):
    return f'<div class="page-head"><div><div class="eyebrow">FOLLOW-UP</div><h1>Firmware update</h1><p class="sub">{sub}</p></div><div>{right}</div></div>'

def seg(opts, on): return '<span class="seg">' + "".join(f'<span class="{"on" if o==on else ""}">{o}</span>' for o in opts) + '</span>'

SETUP = f'''<div class="row"><div class="f">Device type{seg(["All types","Quicktel","Neoway"],"All types")}</div>
<div class="f">Update{seg(["FOTA (GSM)","MOTA (GPS)","Both"],"Both")}</div><div class="f">Send by{seg(["SMS · lead phone","APM API"],"SMS · lead phone")}</div>
<div class="grow"></div><button class="button secondary">Upload IMEI list</button> <button class="button secondary">Export IMEI</button></div>'''

FAIL = "FOTA UPGRADE FAIL\nERR:FTP LOGIN FAILED\nFILE: FV_TN1_1.6.4_GND.bin\nCUR VER: 1.6.2"
OKR = "FOTA UPGRADE OK\nVER: 1.6.4"
# imei, type, version text, percent, class, pill, pillclass, stage, reply
ROWS = [
 ("861850000000017","Neoway","GSM 1.6.2 → 1.6.4<br>MCU 2.0.1 → 2.0.4",100,"","Updated","ok","Both confirmed by APM",""),
 ("866000000000024","Quicktel","GSM 1.6.0 → 1.6.2<br>MCU 2.0.1 → 2.0.4",65,"run","MOTA running","idle","GSM done · MCU sent, waiting for reply",""),
 ("861850000000031","Neoway","GSM 1.6.2 → 1.6.4",40,"bad","Failed","bad","Device replied with an error",FAIL),
 ("866000000000048","Quicktel","GSM 1.6.0 → 1.6.2",75,"warn","Not confirmed","warn","No new version after 30 min",""),
 ("866000000000055","Quicktel","GSM ? → 1.6.2",15,"run","Reading version","idle","APM had none · GETVDETAILS sent",""),
 ("861850000000062","Neoway","MCU 2.0.4",0,"","Skipped","idle","Already on target version",""),
]
def bar(p,c): return f'<div class="bar {c}"><i style="width:{p}%"></i></div>'
def pill(t,c): return f'<span class="hpill {c}">{t}</span>'

def table(rows, checks=True):
    out = '<div class="table-wrap"><table class="compact"><thead><tr>' + ('<th>☐</th>' if checks else '') + '<th>IMEI</th><th>Version</th><th>Progress</th><th>Status</th><th></th></tr></thead><tbody>'
    for imei,t,v,p,c,pl,pc,stage,reply in rows:
        r = f'<pre class="reply" style="margin-top:8px">{reply}</pre>' if reply else ""
        btn = '<button class="button secondary">Retry</button>' if pl in ("Failed","Not confirmed") else ""
        out += '<tr>' + ('<td>☐</td>' if checks else '') + f'<td class="imei"><b>{imei}</b><div class="stage">{t}</div></td><td>{v}</td><td>{bar(p,c)}<div class="stage">{stage}</div>{r}</td><td>{pill(pl,pc)}</td><td>{btn}</td></tr>'
    return out + '</tbody></table></div>'

def metrics(items):
    return '<div class="metrics">' + "".join(f'<div class="card metric"><div class="card-body"><div class="stage">{k}</div><div class="metric-value">{v}</div></div></div>' for k,v in items) + '</div>'

# A: one page: setup bar, counts, table
a = head("Devices that are online and on an older version.", '<button class="button secondary">Past runs &amp; report</button>') \
  + f'<div class="card"><div class="card-body">{SETUP}</div></div>' \
  + metrics([("In this run",48),("Updated",21),("Running",10),("Failed",4),("Not confirmed",2)]) \
  + '<div class="card"><div class="card-head"><h2>Run 14 · 31 of 48 finished</h2><span><button class="button secondary">Retry all failed (6)</button> <button class="button secondary">Download report</button> <button class="button danger">Stop</button></span></div><div class="card-body">' \
  + '<div class="chips" style="margin-bottom:10px"><span class="chip on">All 48</span><span class="chip">Running 10</span><span class="chip">Failed 4</span><span class="chip">Not confirmed 2</span><span class="chip">Skipped 11</span></div>' + table(ROWS) + '</div></div>'

# B: step wizard, shown on step 2 (check before start)
pre = [("861850000000017","Neoway","1.6.2","2.0.1","FV_TN1_1.6.4_GND.bin","Will update","ok"),
       ("866000000000024","Quicktel","1.6.0","2.0.1","quicktel.bin","Will update","ok"),
       ("866000000000055","Quicktel","not in APM","not in APM","quicktel.bin","Will ask device first","warn"),
       ("861850000000062","Neoway","1.6.4","2.0.4","—","Skipped: already current","idle"),
       ("866000000000079","Quicktel","1.6.0","2.0.1","—","Skipped: offline","idle")]
b = head("Four steps. Nothing is sent until you confirm.") \
  + '<div class="steps"><div class="done">✓ 1 · Choose devices</div><div class="on">2 · Check</div><div>3 · Update</div><div>4 · Report</div></div>' \
  + f'<div class="card"><div class="card-body">{SETUP}</div></div>' \
  + '<div class="card"><div class="card-head"><h2>Check: 37 of 48 will be updated</h2><span class="sub">11 skipped</span></div><div class="card-body"><div class="table-wrap"><table class="compact"><thead><tr><th>☑</th><th>IMEI</th><th>Type</th><th>GSM now</th><th>MCU now</th><th>File</th><th>Result</th></tr></thead><tbody>' \
  + "".join(f'<tr><td>{"☑" if c!="idle" else "☐"}</td><td><b>{i}</b></td><td>{t}</td><td>{g}</td><td>{m}</td><td>{f}</td><td>{pill(s,c)}</td></tr>' for i,t,g,m,f,s,c in pre) \
  + '</tbody></table></div><p class="row" style="margin-top:18px"><button class="button secondary">Back</button><span class="grow"></span><span class="sub">About 4 minutes to send by SMS</span> <span class="f">Type <b>UPDATE 37</b><input value="" style="width:180px"></span><button class="button">Start update</button></p></div></div>'

# C: list on the left, one device's story on the right
lst = "".join(f'<div class="li{" sel" if pl=="Failed" else ""}"><div class="top"><b>{i}</b>{pill(pl,pc)}</div>{bar(p,c)}<div class="stage">{t} · {s}</div></div>' for i,t,v,p,c,pl,pc,s,r in ROWS)
c = head("Run 14 · 31 of 48 finished.", '<button class="button secondary">Retry all failed (6)</button> <button class="button secondary">Download report</button> <button class="button danger">Stop</button>') \
  + f'<div class="card"><div class="card-body">{SETUP}</div></div><div class="split"><div class="card"><div class="card-head"><h2>Devices</h2><span class="chips"><span class="chip on">All</span><span class="chip">Failed 4</span></span></div>{lst}</div>' \
  + f'''<div class="card"><div class="card-head"><h2>861850000000031 · Neoway</h2><button class="button">Retry this device</button></div><div class="card-body">
<p class="row"><span class="f">GSM now<b style="font-size:20px;color:#14261f">1.6.2</b></span><span class="f">Target<b style="font-size:20px;color:#14261f">1.6.4</b></span><span class="f">SIM make<b style="font-size:20px;color:#14261f">GND</b></span></p>{bar(40,"bad")}
<ul class="tl" style="margin-top:18px"><li><small>2:05 pm</small>Version read from APM: GSM 1.6.2</li><li><small>2:06 pm</small>SET FOTA sent by SMS from the lead's phone (FTP login hidden)</li>
<li class="bad"><small>2:07 pm · device reply 1</small><pre class="reply okr">FOTA START\nDOWNLOADING FV_TN1_1.6.4_GND.bin</pre></li><li class="bad"><small>2:11 pm · device reply 2</small><pre class="reply">{FAIL}</pre></li></ul></div></div></div>'''

for name, body in (("A-dashboard", a), ("B-wizard", b), ("C-device-detail", c)):
    (here / f"{name}.html").write_text(shell(name, body), encoding="utf-8")
