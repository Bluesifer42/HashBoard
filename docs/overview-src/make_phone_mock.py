# Builds a copy of HashBoard's real phone page that shows made-up data (no server, no real projects or tasks),
# for a screenshot in the overview PDF.
import json, os, re
HERE = os.path.dirname(os.path.abspath(__file__))
src = open(r"D:\Projects\HashBoard\src\HashBoard\Services\PhonePage.cs", encoding="utf-8").read()
html = src.split('public const string Html = """', 1)[1].split('\n""";', 1)[0].lstrip("\n")

state = {
    "pc": "MY-PC", "version": "0.18.8", "at": "15:20:04",
    "jiggler": {"running": True, "until": "02:25 Wed", "left": "11h 5m", "night": True, "byAgent": False, "guard": ""},
    "vpn": {"provider": "windscribe", "state": "On - Amsterdam", "on": True, "note": "On while programs are using it.",
            "allowance": "Used 3.10 GB of 10.00 GB this month (6.90 GB left).", "problem": "", "users": ["Archivist"]},
    "tasks": [
        {"source": "Jellyfin", "name": "Big Buck Bunny (2008)", "pct": 35, "detail": "Sam on Living room TV", "running": True, "failed": False},
        {"source": "Archivist", "name": "Sita Sings the Blues (2008)", "pct": 87, "detail": "1.31 of 1.50 GB, 2.4 MB/s, about 2 min left", "running": True, "failed": False},
        {"source": "Recorder", "name": "Screen 1", "pct": None, "detail": "4:12 · 310 MB · 2 marks", "running": True, "failed": False},
        {"source": "Disc rip", "name": "Night of the Living Dead (1968)", "pct": 42, "detail": "Ripping the main film, about 14 min left", "running": True, "failed": False},
    ],
    "todos": [
        {"id": "a1b2c3d4", "text": "Approve the Play Store listing", "why": "needs your OK", "project": "ScanGo", "age": "12 min ago",
         "whyLong": "Something is waiting for your OK before it carries on.", "steps": ["Open the Play Console", "Check the screenshots", "Press Send for review"],
         "addedBy": "an agent in ScanGo", "added": "Tue 24 Nov, 15:08"},
        {"id": "e5f6a7b8", "text": "Check the payout numbers by hand", "why": "needs you to check", "project": "ScanGo", "age": "1 h ago",
         "whyLong": "Something needs you to check it with your own eyes.", "steps": ["Compare three payouts with the distances on the map"],
         "addedBy": "you", "added": "Tue 24 Nov, 14:20"},
    ],
    "projects": [
        {"name": "ScanGo", "state": "Active", "focus": True, "next": "Ship 1.4 to the Play Store", "open": 2, "quietDays": 0},
        {"name": "Backlot", "state": "Active", "focus": False, "next": "Wire the audio mixer", "open": 0, "quietDays": 0},
        {"name": "Storeforge", "state": "Active", "focus": False, "next": "", "open": 0, "quietDays": 30},
    ],
    "agent": {"listening": True, "registered": True, "status": "The HashBoard agent is listening.", "recent": []},
    "pausedUntil": "",
    "services": [
        {"name": "admin-server", "group": "ScanGo", "up": True, "busy": False, "state": "Running", "light": "ok", "detail": "up 2 h 10 min", "caution": "", "paused": False, "port": 0},
        {"name": "admin-client", "group": "ScanGo", "up": True, "busy": False, "state": "Running", "light": "ok", "detail": "up 2 h 10 min", "caution": "", "paused": False, "port": 0},
        {"name": "jellyfin", "group": "Media", "up": True, "busy": False, "state": "Running", "light": "ok", "detail": "up 1 d 10 h", "caution": "Right now: Sam is watching on Living room TV", "paused": False, "port": 0},
        {"name": "archivist", "group": "Media", "up": True, "busy": False, "state": "Running", "light": "ok", "detail": "up 20 min", "caution": "", "paused": False, "port": 8788},
    ],
}
demo = ("<script>\n// demo only: answers the page's requests with made-up data\n"
        "try { localStorage.setItem('hashboard-key', 'demo'); } catch (e) {}\n"
        "const DEMO = " + json.dumps(state) + ";\n"
        "window.fetch = async () => ({ status: 200, ok: true, json: async () => DEMO });\n"
        "</script>\n")
i = html.index("<script>\n\"use strict\";")
out = html[:i] + demo + html[i:]
# Chrome won't make a window narrower than about 500px, so the page itself is held at a phone's 390px
# (screenshot the window at 500px wide and keep the left 390).
out = out.replace("</head>", "<style>html, body { width: 390px !important; max-width: 390px !important; box-sizing: border-box; overflow-x: hidden; }</style>\n</head>", 1)
open(os.path.join(HERE, "phone-mock.html"), "w", encoding="utf-8").write(out)
print("written", len(out))
