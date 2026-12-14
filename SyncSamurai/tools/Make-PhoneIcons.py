"""Gives the Android and iOS agents the standard logo.  Run from the project folder: python tools/Make-PhoneIcons.py"""
import json, os
from PIL import Image

BACK = "#101014"
logo = Image.open("assets/logos/black-window.png").convert("RGBA")


def placed(canvas, size, background):
    picture = Image.new("RGBA", (canvas, canvas), background)
    picture.alpha_composite(logo.resize((size, size), Image.LANCZOS), ((canvas - size) // 2,) * 2)
    return picture


# Android adaptive icon: 108dp canvas, of which launchers show a 72dp circle or square.
placed(432, 288, (0, 0, 0, 0)).save("agents/android/app/src/main/res/drawable-nodpi/ic_fg.png", optimize=True)

# iOS: one 1024px picture, no see-through parts.
folder = "agents/ios/SyncSamuraiAgent/Assets.xcassets"
os.makedirs(folder + "/AppIcon.appiconset", exist_ok=True)
placed(1024, 920, BACK).convert("RGB").save(folder + "/AppIcon.appiconset/AppIcon.png", optimize=True)
info = {"author": "xcode", "version": 1}
for path, body in (("", {"info": info}),
                   ("/AppIcon.appiconset", {"images": [{"filename": "AppIcon.png", "idiom": "universal",
                                                        "platform": "ios", "size": "1024x1024"}], "info": info})):
    with open(folder + path + "/Contents.json", "w", newline="\n") as f:
        json.dump(body, f, indent=2)
