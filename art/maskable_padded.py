# Android shows only the middle two-thirds of a "maskable" icon (an adaptive icon: 72 of 108 units), then rounds it.
# This makes padded copies: the owner's art, shrunk into that visible middle, on a blurred and darkened copy of
# itself that fills the edges Android crops away. It also previews the phone's crop, for checking before reinstalling.
#
#   maskable_padded.py simulate <icon.png> <preview.png>                  how the phone crops an icon as it is
#   maskable_padded.py make <art.png> <out_prefix> <scale> <preview.png>  writes <out_prefix>192.png and 512.png
import sys
from PIL import Image, ImageDraw, ImageFilter, ImageEnhance

VISIBLE = 72 / 108          # the part of an adaptive icon a launcher shows


def rounded_mask(size, radius_frac):
    m = Image.new("L", (size, size), 0)
    ImageDraw.Draw(m).rounded_rectangle([0, 0, size - 1, size - 1], radius=int(size * radius_frac), fill=255)
    return m


def phone_view(icon, out_size=192, visible=VISIBLE):
    """The launcher's view: the middle part (72/108 by the spec), scaled to the icon size, in a rounded-square mask."""
    s = icon.size[0]
    cut = int(round(s * (1 - visible) / 2))
    view = icon.crop((cut, cut, s - cut, s - cut)).resize((out_size, out_size), Image.LANCZOS).convert("RGBA")
    view.putalpha(rounded_mask(out_size, 0.34))
    return view


def art_body(path):
    """The art as RGBA, trimmed to its solid part (an icon with see-through corners and a glow is trimmed to the solid shape)."""
    im = Image.open(path).convert("RGBA")
    box = im.getchannel("A").point(lambda v: 255 if v > 200 else 0).getbbox()
    im = im.crop(box)
    side = max(im.size)
    sq = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    sq.alpha_composite(im, ((side - im.width) // 2, (side - im.height) // 2))
    return sq


def make(art_path, out_prefix, scale, preview_path):
    art = art_body(art_path)
    size = 1024
    # background: the art itself, blown up, blurred and darkened, so the cropped-away edge matches the icon's colours
    bg = art.resize((size, size), Image.LANCZOS).convert("RGB").filter(ImageFilter.GaussianBlur(size * 0.04))
    bg = ImageEnhance.Brightness(bg).enhance(0.45).convert("RGBA")
    fg_size = int(size * scale)
    fg = art.resize((fg_size, fg_size), Image.LANCZOS)
    # round the art's own corners off, so its dark outer corners don't show as patches on the background
    alpha = Image.composite(fg.getchannel("A"), Image.new("L", fg.size, 0), rounded_mask(fg_size, 0.17))
    fg.putalpha(alpha)
    canvas = bg.copy()
    off = (size - fg_size) // 2
    canvas.alpha_composite(fg, (off, off))
    canvas = canvas.convert("RGB")
    for px in (192, 512):
        canvas.resize((px, px), Image.LANCZOS).save(f"{out_prefix}{px}.png", optimize=True)
    # left: the strict crop (the spec's 72/108); middle: about what the owner's Samsung showed; right: the whole image
    sheet = Image.new("RGBA", (192 * 3 + 80, 232), (120, 128, 140, 255))
    sheet.alpha_composite(phone_view(canvas, visible=VISIBLE), (20, 20))
    sheet.alpha_composite(phone_view(canvas, visible=0.77), (232, 20))
    sheet.alpha_composite(canvas.resize((192, 192), Image.LANCZOS).convert("RGBA"), (444, 20))
    sheet.save(preview_path)


if sys.argv[1] == "simulate":
    icon = Image.open(sys.argv[2]).convert("RGB")
    bg = Image.new("RGBA", (232, 232), (120, 128, 140, 255))
    bg.alpha_composite(phone_view(icon), (20, 20))
    bg.save(sys.argv[3])
else:
    make(sys.argv[2], sys.argv[3], float(sys.argv[4]), sys.argv[5])
print("done")
