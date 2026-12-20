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


def line_movement(c, w):
    x0, x1 = 30, 294
    for y, color, name in ((132, RED, "ENEMY FRONT"), (84, GREEN, "FRIENDLY FRONT"), (40, MUTED, "RECOVERY EDGE")):
        rule(c, x0, y, x1, y, color, 0.8)
        text(c, name, x1 + 17, y - 3, 9, color, BOLD)
    for x in (64, 125, 186, 247):
        marker(c, x, 132, color=RED, radius=7)
        marker(c, x, 57 if x == 186 else 84, color=GREEN, radius=7)
    arrow(c, 186, 68, 186, 83)
    text(c, "close", 195, 69, 8, GREEN)
    text(c, "Neighbors stay in place", x1 + 17, 107, 9, MUTED)
    text(c, "Move for range, alignment or pressure. No timed retreat.", 27, 15, 8, MUTED)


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
    for i, (title, sub, angle) in enumerate((
        ("FREE LOOK", "Keep both in view", 112),
        ("ATTACK", "Aim at your target", 90),
        ("SIDE BLOCK", "Face the incoming swing", 141),
    )):
        mid = (i + 0.5) * w / 3
        text(c, title, mid, 148, 9, GREEN, BOLD, True)
        text(c, sub, mid, 22, 9, MUTED, FONT, True)
        marker(c, mid, 53, "F", GREEN, 10)
        marker(c, mid, 121, "A", RED, 10)
        marker(c, mid - 52, 95, "B", RED, 10)
        a = math.radians(angle)
        arrow(c, mid + 12 * math.cos(a), 53 + 12 * math.sin(a),
              mid + 52 * math.cos(a), 53 + 52 * math.sin(a), RED if i == 2 else GREEN)
        if i == 0:
            for end in (58, 155):
                a = math.radians(end)
                rule(c, mid + 12 * math.cos(a), 53 + 12 * math.sin(a),
                     mid + 56 * math.cos(a), 53 + 56 * math.sin(a), MUTED, 0.6)
    text(c, "F: fighter     A: committed opponent     B: nearby threat", w / 2, 8, 8, MUTED, FONT, True)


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


FIGURES = {f.__name__: f for f in (overview, coverage, line_movement, attack_defense, facing, watch_for)}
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
