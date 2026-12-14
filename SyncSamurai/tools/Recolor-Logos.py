"""Makes the blue and gold logo choices from the red ones in assets/logos.  Run from the project folder: python tools/Recolor-Logos.py"""
import colorsys
from PIL import Image

FOLDER = "assets/logos/"
SIZES = [(n, n) for n in (256, 128, 64, 48, 32, 24, 16)]
GOLD = ["#000000", "#3A2400", "#8A5A06", "#D9A521", "#FFD95E", "#FFF6CF"]
CRIMSON = ["#000000", "#20000A", "#48000F", "#72041A", "#9E0A26", "#C41834"]


def unit(x):
    return 0.0 if x < 0 else 1.0 if x > 1 else x


def ramp(colours, value):
    """The colour for a brightness (0..1) along a run of colours, darkest first."""
    stops = [tuple(int(c[i:i + 2], 16) / 255 for i in (1, 3, 5)) for c in colours]
    at = unit(value) * (len(stops) - 1)
    i = min(int(at), len(stops) - 2)
    return tuple(a + (b - a) * (at - i) for a, b in zip(stops[i], stops[i + 1]))


def repaint(name, pixel):
    """Every pixel goes through `pixel(rgb, hsv, how_red, how_white_or_silver)`; the see-through parts stay as they are."""
    logo = Image.open(FOLDER + name + ".png").convert("RGBA")
    seen = {}
    out = []
    for r, g, b, a in getattr(logo, "get_flattened_data", logo.getdata)():
        if (r, g, b) not in seen:
            h, s, v = colorsys.rgb_to_hsv(r / 255, g / 255, b / 255)
            red = unit((22 - min(h, 1 - h) * 256) / 8) * unit((s * 255 - 40) / 50)
            pale = unit((95 - s * 255) / 40) * unit((v * 255 - 60) / 60)
            seen[r, g, b] = tuple(round(unit(c) * 255) for c in pixel((r / 255, g / 255, b / 255), (h, s, v), red, pale))
        out.append(seen[r, g, b] + (a,))
    result = Image.new("RGBA", logo.size)
    result.putdata(out)
    return result


def blend(a, b, amount):
    return tuple(x + (y - x) * amount for x, y in zip(a, b))


def turned(name, hue, strength=1.0, lift=1.0):
    """The red parts in another hue (0..255); `lift` under 1 brightens, since blue looks darker than red."""
    def pixel(rgb, hsv, red, pale):
        return blend(rgb, colorsys.hsv_to_rgb(hue / 256, unit(hsv[1] * strength), hsv[2] ** lift), red)
    return repaint(name, pixel)


def gilded(name, red_to=None, pale_to=None):
    def pixel(rgb, hsv, red, pale):
        out = rgb
        if red_to:
            out = blend(out, ramp(red_to, hsv[2] ** 0.85), unit(red * 4))
        if pale_to:
            out = blend(out, ramp(pale_to, hsv[2]), unit(pale * 4))
        return out
    return repaint(name, pixel)


CHOICES = {
    "sapphire": lambda: turned("ruby", 154, lift=0.85),
    "cut-sapphire": lambda: turned("cut-ruby", 158, lift=0.85),
    "midnight-blue": lambda: turned("black-window", 160, lift=0.72),
    "ice-blue": lambda: turned("scarlet", 138, strength=0.8, lift=0.9),
    "steel-blue": lambda: turned("brushed-steel", 148, lift=0.75),
    "crimson-gold": lambda: gilded("deep-ruby", pale_to=GOLD),
    "ruby-gold": lambda: gilded("triple-ring", pale_to=GOLD),
    "black-gold": lambda: gilded("black-window", red_to=GOLD),
    "gold-crimson": lambda: gilded("ruby", red_to=GOLD, pale_to=CRIMSON),
}

for name, make in CHOICES.items():
    picture = make()
    picture.save(FOLDER + name + ".png", optimize=True)
    picture.save(FOLDER + name + ".ico", sizes=SIZES)
    print(name)
