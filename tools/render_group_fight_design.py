"""Render the player-facing group-fight guide into a vector PDF."""

import argparse
import html
import math
import os
import re
from pathlib import Path

from reportlab.lib.colors import HexColor, white
from reportlab.lib.pagesizes import A4
from reportlab.lib.styles import ParagraphStyle
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.pdfgen import canvas
from reportlab.platypus import Paragraph


PAPER = HexColor("#FBF7EF")
INK = HexColor("#172A22")
MUTED = HexColor("#53635A")
GREEN = HexColor("#12705B")
RED = HexColor("#A1432C")
GOLD = HexColor("#E9BC63")
LINE = HexColor("#D6D9CB")
LIGHT = HexColor("#EDF2E8")
W, H = A4
M = 42
FONT, BOLD, TITLE = "Helvetica", "Helvetica-Bold", "Times-Bold"
fonts = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts"
if all((fonts / file).exists() for file in ("segoeui.ttf", "segoeuib.ttf", "georgia.ttf")):
    FONT, BOLD, TITLE = "Segoe", "Segoe-Bold", "Georgia"
    for name, file in ((FONT, "segoeui.ttf"), (BOLD, "segoeuib.ttf"), (TITLE, "georgia.ttf")):
        pdfmetrics.registerFont(TTFont(name, str(fonts / file)))
    pdfmetrics.registerFontFamily(FONT, normal=FONT, bold=BOLD, italic=FONT, boldItalic=BOLD)


def text(c, s, x, y, size=10, color=INK, font=FONT, center=False):
    c.setFont(font, size)
    c.setFillColor(color)
    (c.drawCentredString if center else c.drawString)(x, y, s)


def rule(c, x1, y1, x2, y2, color=LINE, width=1):
    c.setLineWidth(width)
    c.setStrokeColor(color)
    c.line(x1, y1, x2, y2)


def arrow(c, x1, y1, x2, y2, color=GREEN, dashed=False):
    c.saveState()
    if dashed:
        c.setDash(3, 3)
    rule(c, x1, y1, x2, y2, color, 1.5)
    c.restoreState()
    a = math.atan2(y2 - y1, x2 - x1)
    for offset in (-0.56, 0.56):
        rule(c, x2, y2, x2 - 7 * math.cos(a + offset), y2 - 7 * math.sin(a + offset), color, 1.5)


def box(c, x, y, w, h, title, subtitle="", fill=white):
    c.setFillColor(fill)
    c.setStrokeColor(LINE)
    c.roundRect(x, y, w, h, 6, stroke=1, fill=1)
    text(c, title, x + w / 2, y + h / 2 + (4 if subtitle else -3), 10, INK, BOLD, True)
    if subtitle:
        text(c, subtitle, x + w / 2, y + h / 2 - 10, 8, MUTED, FONT, True)


def marker(c, x, y, label="", color=GREEN, radius=8):
    c.setFillColor(color)
    c.circle(x, y, radius, fill=1, stroke=0)
    if label:
        text(c, label, x, y - 3, 8, white, BOLD, True)


def overview(c, w):
    for n, name in enumerate(("ADVANCE TOGETHER", "FIGHT IN A LOOSE LINE", "RECOVER AFTER CONTACT")):
        x = 11 + n * (w - 22) / 3
        width = (w - 22) / 3
        text(c, name, x + width / 2, 145, 9, GREEN, BOLD, True)
        for j in range(3):
            marker(c, x + width / 2 + (j - 1) * 30, 101, color=RED)
            if n != 2 or j != 2:
                marker(c, x + width / 2 + (j - 1) * 30, 47 if n == 0 else 64)
        if n == 0:
            arrow(c, x + width / 2, 60, x + width / 2, 87)
        elif n == 1:
            arrow(c, x + width / 2, 76, x + width / 2, 89)
            arrow(c, x + width / 2 + 15, 88, x + width / 2 + 15, 75, MUTED)
        else:
            marker(c, x + width / 2 + 48, 38, color=GREEN)
            arrow(c, x + width / 2 + 40, 47, x + width / 2 + 32, 62)
    text(c, "Friendly line", 28, 16, 8, GREEN, BOLD)
    text(c, "Enemy front", 104, 16, 8, RED, BOLD)


def coverage(c, w):
    rule(c, w / 2, 35, w / 2, 148)
    for i, title in enumerate(("BOTH CHASE ONE", "BOTH ENEMIES COVERED")):
        mid = (i + 0.5) * w / 2
        left, right = mid - 56, mid + 56
        text(c, title, mid, 147, 9, RED if i == 0 else GREEN, BOLD, True)
        for x, label, friendly in ((left, "YOU", True), (right, "ALLY", True),
                                   (left, "A", False), (right, "B", False)):
            y = 53 if friendly else 111
            marker(c, x, y, label, GREEN if friendly else RED, 14)
        arrow(c, left, 68, left, 95)
        if i:
            arrow(c, right, 68, right, 95)
        else:
            arrow(c, right - 14, 61, left + 13, 103, RED, True)
            text(c, "Left free", right, 89, 8.5, RED, FONT, True)
    text(c, "Top-down view: arrows show who intends to fight whom.", w / 2, 16, 9, MUTED, FONT, True)


def dots(c, mid, y, xs, color=GREEN, radius=6):
    for x in xs:
        marker(c, mid + x, y, color=color, radius=radius)


def panels(c, w, titles):
    mids = [(i + 0.5) * w / len(titles) for i in range(len(titles))]
    for i, (mid, title) in enumerate(zip(mids, titles)):
        text(c, title, mid, 150, 9, GREEN, BOLD, True)
        if i:
            rule(c, i * w / len(titles), 28, i * w / len(titles), 145)
    return mids


def distribution(c, w):
    a, b, d = panels(c, w, ("SAME NUMBERS", "WE HAVE MORE", "THEY HAVE MORE"))
    dots(c, a, 110, (-51, -17, 17, 51), RED)
    dots(c, a, 62, (-51, -17, 17, 51))
    for x in (-51, -17, 17, 51):
        arrow(c, a + x, 72, a + x, 99)
    dots(c, b, 110, (-36, 0, 36), RED)
    dots(c, b, 62, (-45, -27, -9, 9, 27, 45))
    for x, y in ((-45, -36), (-27, -36), (-9, 0), (9, 0), (27, 36), (45, 36)):
        arrow(c, b + x, 71, b + y, 100)
    dots(c, d, 110, (-56, -28, 0, 28, 56), RED)
    dots(c, d, 62, (-42, 0, 42))
    for x, y in ((-42, -56), (0, 0), (42, 56)):
        arrow(c, d + x, 71, d + y, 100)
    text(c, "Red: enemy     Green: your side     Arrows: the man each one takes", w / 2, 16, 9, MUTED, FONT, True)


def line_movement(c, w):
    a, b = panels(c, w, ("SHIFT TOGETHER", "DON'T CHASE"))
    dots(c, a, 112, (-80, -48, -16, 16), RED, 7)
    dots(c, a, 58, (-40, -8, 24, 56))
    for x in (-40, -8, 24, 56):
        arrow(c, a + x - 8, 66, a + x - 34, 90)
    dots(c, b, 100, (-45, -5), RED, 7)
    dots(c, b, 62, (-45, -5, 35))
    marker(c, b + 62, 130, color=RED, radius=7)
    arrow(c, b + 62, 120, b + 92, 132, RED, True)
    arrow(c, b + 35, 72, b + 2, 92)
    text(c, "Runs away", b + 66, 108, 8.5, RED, FONT, True)
    text(c, "Stay, and help the man beside you instead.", b, 34, 9, MUTED, FONT, True)


def no_shove(c, w):
    a, b = panels(c, w, ("A FRIEND IS IN THE WAY", "A FIGHT IS IN THE WAY"))
    marker(c, a, 125, color=RED, radius=9)
    marker(c, a, 85, color=GREEN, radius=9)
    marker(c, a, 42, "ME", GREEN, 11)
    arrow(c, a + 9, 50, a + 38, 82)
    arrow(c, a + 38, 82, a + 13, 116)
    rule(c, a - 6, 58, a + 6, 70, RED, 2)
    rule(c, a - 6, 70, a + 6, 58, RED, 2)
    marker(c, b - 40, 85, color=GREEN, radius=9)
    marker(c, b + 2, 85, color=RED, radius=9)
    rule(c, b - 30, 85, b - 8, 85, GOLD, 3)
    marker(c, b - 19, 42, "ME", GREEN, 11)
    marker(c, b + 4, 128, color=RED, radius=9)
    arrow(c, b - 8, 46, b + 36, 72)
    arrow(c, b + 36, 72, b + 12, 118)
    text(c, "Go around, or wait. Never push.", w / 2, 16, 9, MUTED, FONT, True)


def rescue(c, w):
    a, b = panels(c, w, ("ALONE: JOIN A FRIEND", "PINCHED: STEP, THEN COVER BOTH"))
    marker(c, a - 72, 48, "ME", GREEN, 11)
    marker(c, a + 36, 90, color=GREEN, radius=9)
    marker(c, a + 36, 124, color=RED, radius=9)
    for x in (-66, -36):
        marker(c, a + x, 124, color=RED, radius=9)
    arrow(c, a - 60, 54, a + 8, 86)
    marker(c, b - 14, 82, "ME", GREEN, 11)
    marker(c, b - 14, 123, "A", RED, 10)
    marker(c, b - 39, 47, "B", RED, 10)
    arrow(c, b - 2, 82, b + 54, 82, GOLD, True)
    marker(c, b + 65, 82, color=GREEN, radius=8)
    rule(c, b + 61, 87, b - 3, 122, MUTED)
    rule(c, b + 61, 77, b - 27, 48, MUTED)
    arrow(c, b + 55, 82, b + 17, 83)
    text(c, "Dashed: exit. Green arrow: new look.", b, 16, 9, MUTED, FONT, True)


def give_ground(c, w):
    for mid, ys, enemy, note in zip(
            panels(c, w, ("1. ONE BACKS OFF", "2. NEIGHBOURS EASE", "3. PUSH AGAIN")),
            ((82, 48, 82), (68, 48, 68), (92, 92, 92)),
            (116, 116, 128),
            ("fooled or hit", "no hole in the line", "when they give way")):
        dots(c, mid, enemy, (-34, 0, 34), RED, 8)
        for x, y in zip((-34, 0, 34), ys):
            marker(c, mid + x, y, color=GREEN, radius=8)
        text(c, note, mid, 18, 9, MUTED, FONT, True)


def numbers(c, w):
    rows = (("Share of samples", "8v8 before", "8v8 now", "20v20 before", "20v20 now"),
            ("Beside a teammate", "92%", "91%", "89%", "93%"),
            ("Shoving a friend", "0%", "0%", "0%", "0%"),
            ("Enemy at their back", "0%", "0%", "4%", "3%"),
            ("Enemy within reach", "83%", "83%", "59%", "61%"))
    xs = (20, 195, 280, 370, 460)
    for n, row in enumerate(rows):
        y = 140 - n * 27
        for i, (x, value) in enumerate(zip(xs, row)):
            head = n == 0 or i == 0
            text(c, value, x if i == 0 else x + 18, y, 8.5 if n == 0 else 11,
                 GREEN if n and i in (2, 4) else INK, BOLD if head or i in (2, 4) else FONT, i > 0)
        rule(c, 16, y - 9, w - 16, y - 9)
    text(c, "8v8 line / 20v20 scatter. Green columns show the current build.", w / 2, 10, 8.5, MUTED, FONT, True)


def attack_defense(c, w):
    gap = 32
    bw = (w - 32 - 2 * gap) / 3
    for y, color, row in (
        (99, GREEN, (("Pick an opponent", "That's your target"), ("Close into reach", "Stay near allies"), ("Take the opening", "Attack your target"))),
        (35, RED, (("See a real swing", "It can reach you"), ("Turn and block", "Even from the side"), ("Resume your fight", "Same target"))),
    ):
        for i, (title, subtitle) in enumerate(row):
            x = 16 + i * (bw + gap)
            box(c, x, y, bw, 42, title, subtitle)
            if i < len(row) - 1:
                arrow(c, x + bw + 4, y + 21, x + bw + gap - 4, y + 21, color)
    text(c, "A defensive turn doesn't change who you mean to fight.", w / 2, 15, 9, MUTED, FONT, True)


def facing(c, w):
    a, b, d = panels(c, w, ("1. START", "2. CHECK THE ROUTE", "3. TEST YOUR AIM"))
    for mid in (a, b, d):
        marker(c, mid + 57, 133, "A", RED, 10)
        marker(c, mid - 40, 81, "B", RED, 10)
    marker(c, a + 5, 49, "F", GREEN, 10)
    arrow(c, a + 5, 62, a + 5, 106)
    text(c, "Both are ahead", a, 24, 9, MUTED, FONT, True)
    marker(c, b + 5, 49, radius=4)
    arrow(c, b + 9, 57, b + 28, 106, MUTED, True)
    marker(c, b + 17, 80, radius=4)
    marker(c, b + 29, 109, "F", GREEN, 10)
    text(c, "Check halfway and at arrival", b, 24, 9, MUTED, FONT, True)
    marker(c, d + 29, 109, "F", GREEN, 10)
    arrow(c, d + 39, 117, d + 48, 125)
    rule(c, d + 19, 104, d - 28, 86, RED, 1)
    text(c, "B is behind: reject the push", d, 24, 9, RED, BOLD, True)
    text(c, "F: fighter    A: committed opponent    B: nearby enemy    Dashed arrow: proposed step",
         w / 2, 8, 8, MUTED, FONT, True)


def watch_for(c, w):
    for i, (title, points) in enumerate((
        ("THE LINE BENDS", ((-64, 64), (-32, 70), (0, 61), (32, 73), (64, 68))),
        ("THE LINE BREAKS", ((-63, 83), (-19, 42), (10, 100), (37, 54), (70, 91))),
    )):
        mid = (i + 0.5) * w / 2
        text(c, title, mid, 149, 9, GREEN if not i else RED, BOLD, True)
        if not i:
            for (x, y), (xx, yy) in zip(points, points[1:]):
                rule(c, mid + x, y, mid + xx, yy, GREEN, 1)
        for x, y in points:
            marker(c, mid + x, y)
        for x in (-64, -32, 0, 32, 64):
            marker(c, mid + x, 112, color=RED, radius=7)
    rule(c, w / 2, 40, w / 2, 148)
    text(c, "The front can shift without losing contact between neighbors.", w / 2, 16, 9, MUTED, FONT, True)


def roadmap(c, w):
    layers = [
        ("PAIR THE STEP AND LOOK", "spot a closing flank and protect both bearings", GREEN),
        ("TEST IN BANNERLORD", "confirm the feet and camera follow the plan", GREEN),
        ("NERVE AND SECOND ROW", "next", MUTED),
        ("ATTACK TOGETHER", "later", MUTED),
    ]
    bw, bh, gap = 300, 26, 9
    for i, (title, sub, color) in enumerate(layers):
        x = 16 + i * 46
        y = 122 - i * 40
        c.setFillColor(white)
        c.setStrokeColor(color)
        c.roundRect(x, y, bw, bh, 6, stroke=1, fill=1)
        text(c, title, x + 10, y + 17, 9, INK, BOLD)
        text(c, sub, x + 10, y + 7, 7.5, MUTED)
        if i < len(layers) - 1:
            arrow(c, x + bw - 22, y + 2, x + bw - 2, y - 12, color)
FIGURES = {f.__name__: f for f in (overview, distribution, coverage, line_movement, no_shove, rescue,
                                   give_ground, attack_defense, facing, numbers, watch_for, roadmap)}
BODY = ParagraphStyle("body", fontName=FONT, fontSize=14, leading=20.5, textColor=INK)
SUB = ParagraphStyle("sub", fontName=BOLD, fontSize=14, leading=19, textColor=GREEN)


def rich(md):
    md = html.escape(md)
    md = re.sub(r"`([^`]+)`", r'<font name="Courier" size="9">\1</font>', md)
    return re.sub(r"\*\*(.+?)\*\*", r"<b>\1</b>", md)


def render(source, output):
    markdown = source.read_text(encoding="utf-8")
    parts = re.split(r"^## ", markdown, flags=re.M)
    pages = parts[1:]
    c = canvas.Canvas(str(output), pagesize=A4, pageCompression=1)
    c.setTitle("CombatAI Group Fight - Current Design")
    c.setAuthor("CombatAI project")
    for number, page in enumerate(pages, 1):
        heading, body = page.strip().split("\n", 1)
        section, title = heading.split(" | ", 1)
        c.bookmarkPage(section)
        c.addOutlineEntry(title, section, 0)
        c.setFillColor(PAPER)
        c.rect(0, 0, W, H, fill=1, stroke=0)
        c.setFillColor(GREEN)
        c.rect(0, H - 14, W, 14, fill=1, stroke=0)
        text(c, "COMBATAI   /   GROUP FIGHT DESIGN", M, H - 43, 9, GREEN, BOLD)
        text(c, section, W - M - 20, H - 43, 9, GREEN, BOLD)
        if number == 1:
            text(c, "CombatAI Group Fight", M, H - 99, 37, INK, TITLE)
            text(c, "A PLAYER'S GUIDE TO THE CURRENT DESIGN", M, H - 123, 9.5, GREEN, BOLD)
            y = H - 147
        else:
            title_size = min(29, 29 * (W - 2 * M) / pdfmetrics.stringWidth(title, TITLE, 29))
            text(c, title, M, H - 100, title_size, INK, TITLE)
            y = H - 123
        rule(c, M, y + 9, W - M, y + 9, GOLD, 1.5)
        for line in body.strip().splitlines():
            if not line:
                continue
            if line.startswith("<!-- diagram: "):
                name = line.split()[2]
                height = 173
                y -= height
                c.setFillColor(LIGHT)
                c.roundRect(M, y, W - 2 * M, height, 9, fill=1, stroke=0)
                c.saveState()
                c.translate(M, y)
                FIGURES[name](c, W - 2 * M)
                c.restoreState()
                y -= 13
                continue
            sub = line.startswith("### ")
            bullet = line.startswith("- ")
            if sub:
                y -= 5
                line = line[4:]
            x = M + (13 if bullet else 0)
            if bullet:
                marker(c, M + 3.5, y - 8, radius=2)
                line = line[2:]
            para = Paragraph(rich(line), SUB if sub else BODY)
            _, h = para.wrap(W - M - x, y)
            para.drawOn(c, x, y - h)
            y -= h + (5 if bullet else 9)
        if y < 53:
            raise ValueError(f"Page {number} overflows footer: bottom at {y:.0f}")
        rule(c, M, 43, W - M, 43)
        text(c, "COMBATAI   /   PLAYER GUIDE", M, 26, 8, MUTED, BOLD)
        text(c, f"{number:02d} / {len(pages):02d}", W - M - 42, 26, 8, MUTED, BOLD)
        c.showPage()
    c.save()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    render(args.source, args.output)
