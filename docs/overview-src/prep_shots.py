# Prepares the screenshots for the overview PDF: all test data. Takes out the private module's sidebar entry,
# the test machine's temp-folder paths, and the live jiggler's attached-agent list.
import os
from PIL import Image, ImageDraw, ImageFont
HERE = os.path.dirname(os.path.abspath(__file__))
S = os.path.join(HERE, "shots"); OUT = os.path.join(HERE, "pdf-img"); os.makedirs(OUT, exist_ok=True)
FONT = ImageFont.truetype(r"C:\Windows\Fonts\segoeui.ttf", 13)

def load(name): return Image.open(os.path.join(S, name)).convert("RGB")

def drop_private_nav(im):
    """The sidebar row after Notes (y 370-410) is the private module's; move Settings (y 410-450) up into it."""
    bg = im.getpixel((100, 600))
    band = im.crop((1, 410, 196, 450))
    im.paste(band, (1, 370))
    ImageDraw.Draw(im).rectangle((1, 410, 195, 449), fill=bg)
    return im

def save(im, name): im.save(os.path.join(OUT, name), optimize=True)

save(load("19-home-work.png"), "home.png")
save(load("20-for-you.png"), "foryou.png")
save(load("9-services.png"), "services.png")
save(load("21-access.png"), "access.png")
save(load("25-notes-voice.png"), "notes.png")
save(drop_private_nav(load("4-scheduler.png")), "scheduler.png")
save(drop_private_nav(load("6-keys.png")), "keys.png")
# jiggler: left part only (the attached-agents panel on the right lists live sessions)
save(drop_private_nav(load("3-jiggler-running.png")).crop((0, 0, 772, 760)), "jiggler.png")
# night mode: one screen, scaled down
nm = load("12-night-one-screen.png").crop((0, 0, 1920, 1080)).resize((960, 540), Image.LANCZOS)
save(nm, "night.png")
# projects: the test machine's temp-folder paths become a plain example path / the blank "usual" setting
pr = load("18-projects-track.png"); d = ImageDraw.Draw(pr)
bg = pr.getpixel((700, 395)); d.rectangle((580, 356, 853, 378), fill=bg)
d.text((582, 358), r"D:\Projects\ScanGo", font=FONT, fill=(0xE6, 0xEA, 0xF0))
field = pr.getpixel((252, 600)); d.rectangle((250, 597, 427, 622), fill=field)
save(pr, "projects.png")
# phone: the made-up-data copy of the real phone page, in two halves
ph = Image.open(os.path.join(HERE, "phone-full.png")).convert("RGB")
save(ph.crop((0, 0, 780, 1362)), "phone-top.png")
save(ph.crop((0, 1362, 780, 2960)), "phone-bottom.png")
print(sorted(os.listdir(OUT)))

# Tighter crops for the tour: without the sidebar (Home shows it once) and without empty space, so the text reads bigger.
def crop(name, box, out): save(Image.open(os.path.join(OUT, name)).crop(box), out)
crop("foryou.png", (205, 55, 1135, 528), "foryou-c.png")
crop("projects.png", (205, 50, 1180, 760), "projects-c.png")
crop("services.png", (205, 50, 1170, 655), "services-c.png")
crop("jiggler.png", (205, 55, 772, 600), "jiggler-c.png")
crop("keys.png", (205, 55, 1165, 728), "keys-c.png")
crop("notes.png", (205, 55, 1165, 745), "notes-c.png")
print("cropped")