"""Build the original AOOSTAR Gauge display subset. Requires fontTools for regeneration only.
SPDX-License-Identifier: MIT
"""
from pathlib import Path
from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen

folder = Path(__file__).parent
license_text = (folder / "LICENSE-MIT.txt").read_text(encoding="ascii")
glyphs, widths, mapping = {}, {}, {}

# A 6 by 8 design grid with clipped corners, tabular digits and a 1:9 forward slant.
# Vertices use screen order. Each slash starts an inner counter.
def shape(char, outline, width=6):
    pen = TTGlyphPen(None)
    name = {".": "period", " ": "space", "-": "hyphen"}.get(char, char)
    left = 1000
    for i, part in enumerate(outline.split("/")):
        if not part.strip():
            continue
        points = []
        for coords in part.split():
            x,y = (float(c) for c in coords.split(","))
            y = round(90*(8-y))
            x = round(x*90+y/9+24)
            points.append((x,y))
            left = min(left, x)
        area = sum(a*d-b*c for (a,b),(c,d) in zip(points,points[1:]+points[:1]))
        if (area > 0) == (i==0):
            points.reverse()
        pen.moveTo(points[0])
        for point in points[1:]:
            pen.lineTo(point)
        pen.closePath()
    glyphs[name]=pen.glyph()
    widths[name]=(round(width*90)+108, left if left<1000 else 0)
    if len(char)==1:
        mapping[ord(char)]=name

box = "1.3,0 4.7,0 6,1.3 6,6.7 4.7,8 1.3,8 0,6.7 0,1.3"
hole = "1.6,2 2,1.6 4,1.6 4.4,2 4.4,6 4,6.4 2,6.4 1.6,6"
top = "1.6,1.5 4,1.5 4.4,1.9 4.4,2.9 4,3.3 1.6,3.3"
low = "1.6,4.7 4,4.7 4.4,5.1 4.4,6.1 4,6.5 1.6,6.5"
shape(".notdef", box+"/"+hole)
shape(" ", "", 2)
shape(".", "0,6.4 1.6,6.4 1.6,8 0,8", 1.6)
shape("-", "0,3.3 3.8,3.3 3.8,4.7 0,4.7", 3.8)
shape("0",box+"/"+hole)
shape("1","0.8,1.5 3,0 4.4,0 4.4,8 2.7,8 2.7,2 0.8,3.2")
shape("2","0,0 4.8,0 6,1.2 6,3.6 4.8,4.8 2,4.8 1.6,5.2 1.6,6.4 6,6.4 6,8 0,8 0,4.5 1.2,3.3 4,3.3 4.4,2.9 4.4,2 4,1.6 0,1.6")
shape("3","0,0 4.8,0 6,1.2 6,3.2 5.2,4 6,4.8 6,6.8 4.8,8 0,8 0,6.4 4,6.4 4.4,6 4.4,5.1 4,4.7 1.5,4.7 1.5,3.3 4,3.3 4.4,2.9 4.4,2 4,1.6 0,1.6")
shape("4","3.4,0 5.3,0 5.3,4.7 6.2,4.7 6.2,6.2 5.3,6.2 5.3,8 3.7,8 3.7,6.2 0,6.2 0,4.6/1.6,4.7 3.7,4.7 3.7,1.9")
shape("5","0,0 6,0 6,1.6 1.6,1.6 1.6,3.1 4.8,3.1 6,4.3 6,6.8 4.8,8 0,8 0,6.4 4,6.4 4.4,6 4.4,5 4,4.6 0,4.6")
shape("6","1.3,0 5.6,0 5.6,1.6 2,1.6 1.6,2 1.6,3.2 4.8,3.2 6,4.4 6,6.8 4.8,8 1.2,8 0,6.8 0,1.3/"+low)
shape("7","0,0 6,0 6,1.5 2.6,8 0.7,8 4.2,1.6 0,1.6")
shape("8","1.2,0 4.8,0 6,1.2 6,3.2 5.2,4 6,4.8 6,6.8 4.8,8 1.2,8 0,6.8 0,4.8 0.8,4 0,3.2 0,1.2/"+top+"/"+low)
shape("9","1.2,0 4.8,0 6,1.2 6,6.8 4.8,8 0.4,8 0.4,6.4 4,6.4 4.4,6 4.4,4.8 1.2,4.8 0,3.6 0,1.2/"+top)

shape("A","0,8 1.9,0 4.5,0 6.4,8 4.7,8 4.3,6.1 2.1,6.1 1.7,8/2.4,4.6 4,4.6 3.2,1.2",6.4)
shape("B","0,0 4.8,0 6,1.2 6,3.2 5.2,4 6,4.8 6,6.8 4.8,8 0,8/"+top+"/"+low)
shape("C","1.3,0 5.8,0 5.8,1.6 2,1.6 1.6,2 1.6,6 2,6.4 5.8,6.4 5.8,8 1.3,8 0,6.7 0,1.3",5.8)
shape("D","0,0 4.5,0 6,1.5 6,6.5 4.5,8 0,8/1.6,1.6 3.7,1.6 4.4,2.3 4.4,5.7 3.7,6.4 1.6,6.4")
shape("E","0,0 5.6,0 5.6,1.55 1.6,1.55 1.6,3.25 5,3.25 5,4.75 1.6,4.75 1.6,6.45 5.6,6.45 5.6,8 0,8",5.6)
shape("F","0,0 5.6,0 5.6,1.55 1.6,1.55 1.6,3.25 5,3.25 5,4.75 1.6,4.75 1.6,8 0,8",5.6)
shape("G","1.3,0 6,0 6,1.6 2,1.6 1.6,2 1.6,6 2,6.4 4.4,6.4 4.4,4.8 3,4.8 3,3.3 6,3.3 6,8 1.3,8 0,6.7 0,1.3")
shape("H","0,0 1.6,0 1.6,3.2 4.4,3.2 4.4,0 6,0 6,8 4.4,8 4.4,4.8 1.6,4.8 1.6,8 0,8")
shape("I","0,0 1.6,0 1.6,8 0,8",1.6)
shape("J","3.6,0 5.2,0 5.2,6.7 3.9,8 0,8 0,6.4 3.2,6.4 3.6,6",5.2)
shape("K","0,0 1.6,0 1.6,3.4 4.2,0 6.2,0 3.2,3.8 6.3,8 4.2,8 1.6,4.4 1.6,8 0,8",6.3)
shape("L","0,0 1.6,0 1.6,6.4 5.2,6.4 5.2,8 0,8",5.2)
shape("M","0,0 2,0 3.8,4 5.6,0 7.6,0 7.6,8 6,8 6,3 4.3,6.5 3.3,6.5 1.6,3 1.6,8 0,8",7.6)
shape("N","0,0 1.6,0 4.6,5 4.6,0 6.2,0 6.2,8 4.6,8 1.6,3 1.6,8 0,8",6.2)
shape("O",box+"/"+hole)
shape("P","0,0 4.8,0 6,1.2 6,3.6 4.8,4.8 1.6,4.8 1.6,8 0,8/"+top)
shape("Q","1.3,0 4.7,0 6,1.3 6,6.4 6.9,7.4 5.9,8.4 5.3,7.8 4.7,8 1.3,8 0,6.7 0,1.3/1.6,2 2,1.6 4,1.6 4.4,2 4.4,5.1 3.9,4.6 2.9,5.6 3.7,6.4 2,6.4 1.6,6",6.8)
shape("R","0,0 4.8,0 6,1.2 6,3.6 4.8,4.8 4.2,4.8 6.4,8 4.4,8 2.3,4.8 1.6,4.8 1.6,8 0,8/"+top,6.4)
shape("S","1.2,0 5.9,0 5.9,1.6 2,1.6 1.6,2 1.6,2.9 2,3.3 4.8,3.3 6,4.5 6,6.8 4.8,8 0,8 0,6.4 4,6.4 4.4,6 4.4,5.1 4,4.7 1.2,4.7 0,3.5 0,1.2")
shape("T","0,0 6,0 6,1.6 3.8,1.6 3.8,8 2.2,8 2.2,1.6 0,1.6")
shape("U","0,0 1.6,0 1.6,6 2,6.4 4,6.4 4.4,6 4.4,0 6,0 6,6.7 4.7,8 1.3,8 0,6.7")
shape("V","0,0 1.7,0 3.2,6.2 4.7,0 6.4,0 4.4,8 2,8",6.4)
shape("W","0,0 1.6,0 2.3,5.5 3.6,1.7 4.6,1.7 5.9,5.5 6.6,0 8.2,0 7,8 5.2,8 4.1,4.9 3,8 1.2,8",8.2)
shape("X","0,0 1.9,0 3.2,2.6 4.5,0 6.4,0 4.2,4 6.4,8 4.5,8 3.2,5.4 1.9,8 0,8 2.2,4",6.4)
shape("Y","0,0 1.9,0 3.1,3.1 4.3,0 6.2,0 3.9,4.8 3.9,8 2.3,8 2.3,4.8",6.2)
shape("Z","0,0 6,0 6,1.5 2.1,6.4 6,6.4 6,8 0,8 0,6.5 3.9,1.6 0,1.6")
fb=FontBuilder(1000,isTTF=True)
fb.setupGlyphOrder(list(glyphs))
fb.setupCharacterMap(mapping)
fb.setupGlyf(glyphs)
fb.setupHorizontalMetrics(widths)
fb.setupHorizontalHeader(ascent=850,descent=-150)
fb.setupOS2(sTypoAscender=850,sTypoDescender=-150,usWinAscent=850,usWinDescent=150,
            sCapHeight=720,usWeightClass=700,fsType=0)
fb.setupNameTable(dict(familyName="AOOSTAR Gauge",styleName="Regular",
    uniqueFontIdentifier="AOOSTAR Gauge 1.0",fullName="AOOSTAR Gauge",
    psName="AOOSTAR-Gauge",version="Version 1.000",licenseDescription=license_text,
    copyright="Copyright (c) 2026 AOOSTAR Controller contributors"))
fb.setupPost(italicAngle=-6.34)
fb.font.recalcTimestamp=False
fb.font["head"].created=fb.font["head"].modified=3880000000
fb.save(folder / "AOOSTAR-Gauge.ttf")
