# Prepares the screenshots for the overview PDF: all test data from the screen check.
# Usage: python prep_shots.py <screen check output folder>   (HashBoard-Modules\check-out)
# Crops each page, and leaves out the test run's temp-folder paths (they hold the Windows user name) and the live
# jiggler's attached-agent list.
import os, sys
from PIL import Image, ImageDraw, ImageFont
HERE = os.path.dirname(os.path.abspath(__file__))
S = sys.argv[1] if len(sys.argv) > 1 else os.path.join(HERE, "shots")
OUT = os.path.join(HERE, "pdf-img"); os.makedirs(OUT, exist_ok=True)
FONT = ImageFont.truetype(r"C:\Windows\Fonts\segoeui.ttf", 13)

def load(name): return Image.open(os.path.join(S, name)).convert("RGB")
def save(im, name): im.save(os.path.join(OUT, name), optimize=True)

for f in os.listdir(OUT): os.remove(os.path.join(OUT, f))

save(load("19-home-work.png"), "home.png")
save(load("20-for-you.png").crop((205, 55, 1135, 528)), "foryou-c.png")
save(load("9-services.png").crop((205, 50, 1170, 655)), "services-c.png")
save(load("21-access.png"), "access.png")
save(load("25-notes-voice.png").crop((205, 55, 1165, 745)), "notes-c.png")
save(load("6-keys.png").crop((205, 55, 1165, 728)), "keys-c.png")
# jiggler: left part only (the attached-agents panel on the right lists sessions)
save(load("3-jiggler-running.png").crop((205, 55, 772, 600)), "jiggler-c.png")
# night mode: one screen, scaled down
save(load("12-night-one-screen.png").crop((0, 0, 1920, 1080)).resize((960, 540), Image.LANCZOS), "night.png")
# projects: the test run's temp-folder path becomes a plain example path, and the "sessions folder" field is blanked
pr = load("18-projects-track.png"); d = ImageDraw.Draw(pr)
bg = pr.getpixel((700, 395)); d.rectangle((580, 356, 853, 378), fill=bg)
d.text((582, 358), r"D:\Projects\ScanGo", font=FONT, fill=(0xE6, 0xEA, 0xF0))
field = pr.getpixel((252, 600)); d.rectangle((250, 597, 427, 622), fill=field)
save(pr.crop((205, 50, 1180, 760)), "projects-c.png")
# media: down to the end of "right now" (the library below lists the test run's temp folders)
save(load("35-media-page.png").crop((205, 55, 1150, 468)), "media-c.png")
# modules: Archivist and Discs installed (the screen check's own sample module below is left out)
save(load("39-modules-installed.png").crop((205, 55, 1160, 612)), "modules-c.png")
# a setup guide: Media's checks (all made-up: my-pc.tail1234, 192.168.1.50)
save(load("33-media-setup.png").crop((0, 0, 780, 740)), "setup-c.png")
# VPN: the made-up places in the route check are reworded to the VPN side only (no "home" place in the document)
vp = load("41-vpn-on.png"); d = ImageDraw.Draw(vp)
bg = vp.getpixel((600, 352)); d.rectangle((244, 358, 612, 394), fill=bg)
d.text((246, 359), "Last check 12:37: Proven: the VPN route leaves from US (EWR).", font=FONT, fill=(0xA9, 0xB1, 0xBD))
save(vp.crop((205, 55, 1170, 760)), "vpn-c.png")
# Claude (your Anthropic key): the Settings card (made-up key ending WXYZ)
save(load("32-settings-agent.png").crop((205, 120, 1000, 760)), "ai-c.png")
# Recorder while recording: the test run's temp path (it holds the Windows user name) becomes an example path
rc = load("51-record-recording.png"); d = ImageDraw.Draw(rc)
bg = rc.getpixel((900, 290)); d.rectangle((246, 211, 1110, 247), fill=bg)
d.text((248, 212), r"D:\Recordings\2026-12-14 12-37 - Screen 1.mp4", font=FONT, fill=(0xA9, 0xB1, 0xBD))
save(rc.crop((205, 55, 1160, 760)), "record-c.png")
# phone: the made-up-data copy of the real phone page, in two halves
ph = Image.open(os.path.join(HERE, "phone-full.png")).convert("RGB")
save(ph.crop((0, 0, 780, 1900)), "phone-top.png")
save(ph.crop((0, 1900, 780, ph.size[1])), "phone-bottom.png")
print(sorted(os.listdir(OUT)))
