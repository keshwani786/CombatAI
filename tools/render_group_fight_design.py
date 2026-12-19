"""Render the group-fight Markdown into a vector PDF (requires reportlab)."""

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


def pipeline(c, w):
    items = [("Snapshot", "bodies + focus"), ("Perception", "front + claims"), ("Selection", "rank + validate"), ("Publish", "live matrix")]
    bw = 109
    for i, (label, sub) in enumerate(items):
        x = 12 + i * (w - 24 - bw) / 3
        box(c, x, 108, bw, 40, label, sub)
        if i < len(items) - 1:
            arrow(c, x + bw + 1, 128, x + (w - 24 - bw) / 3 - 1, 128)
    for label, sub, x in (("Movement", "local frame + target", 95), ("Combat FSM", "offense + defense", 286)):
        box(c, x, 27, 130, 40, label, sub)
        arrow(c, w - 68, 107, x + 65, 69)
    text(c, "PLANNING  /  0.30 s", 18, 157, 8, MUTED, BOLD)
    text(c, "PER FRAME", 18, 45, 8, MUTED, BOLD)


def pairing(c, w):
    for i, label in enumerate(("ai143 / OBSERVED", "CURRENT RULE / INTENDED")):
        x = 37 + i * (w / 2)
        text(c, label, x + 81, 146, 9, RED if i == 0 else GREEN, BOLD, True)
        for off, y, name, color in ((22, 42, "296", GREEN), (139, 42, "299", GREEN),
                                     (22, 111, "297", RED), (139, 111, "298", RED)):
            marker(c, x + off, y, name, color, 14)
        arrow(c, x + 15, 58, x + 15, 95)
        arrow(c, x + 29, 95, x + 29, 58, RED)
        arrow(c, x + 146, 95, x + 146, 58, RED)
        if i == 0:
            arrow(c, x + 126, 52, x + 38, 101, RED, True)
            text(c, "duplicate", x + 78, 87, 8, RED, FONT, True)
        else:
            arrow(c, x + 132, 58, x + 132, 95)
            text(c, "player claim", x + 52, 75, 8, GREEN)
    rule(c, w / 2, 23, w / 2, 149)
    text(c, "Arrows show intent. Dotted red is the unnecessary double-up.", 14, 14, 8, MUTED)


def decisions(c, w):
    rows = [
        ("01", "Protect an in-flight action", "Only an actual hold prevents a necessary retarget."),
        ("02", "Check threat and existing coverage", "Necessary answers beat ordinary stickiness."),
        ("03", "Rank eligible candidates, then arbitrate", "Tier, incumbent, grade, stable ID."),
        ("04", "Publish a target or explicit HOLD", "Publish first; then movement and offense can use it."),
    ]
    for i, (num, title, desc) in enumerate(rows):
        y = 135 - i * 39
        marker(c, 25, y, num)
        text(c, title, 43, y + 2, 10, INK, BOLD)
        text(c, desc, 43, y - 11, 8.5, MUTED)
        if i < len(rows) - 1:
            arrow(c, 25, y - 10, 25, y - 28, MUTED)


def movement(c, w):
    x0, x1 = 30, 294
    for y, color, name in ((132, RED, "ENEMY FRONT"), (64, GREEN, "STAGING BAND"), (36, MUTED, "RECOVERY EDGE")):
        rule(c, x0, y, x1, y, color, 0.8)
        text(c, name, x1 + 17, y - 3, 9, color, BOLD)
    for x in (64, 125, 186, 247):
        marker(c, x, 132, color=RED, radius=7)
        marker(c, x, 64, color=GREEN, radius=7)
    arrow(c, 186, 77, 186, 110)
    arrow(c, 204, 110, 204, 77, MUTED, True)
    text(c, "dart", 161, 94, 8, GREEN)
    text(c, "return", 211, 94, 8, MUTED)
    rule(c, x1 + 10, 70, x1 + 10, 125, GREEN, 1.3)
    text(c, "1.5-2x reach preference", x1 + 17, 96, 9, MUTED)
    text(c, "Local lane limits apply in band and dart.", 27, 15, 8, MUTED)


def recovery(c, w):
    for cx in (145, 392):
        for x in (cx - 32, cx, cx + 32):
            marker(c, x, 105, color=RED, radius=6)
            marker(c, x, 77, radius=7)
        rule(c, cx - 53, 77, cx + 53, 77, GREEN, 1)
    text(c, "LOCAL FRONT A", 145, 138, 9, GREEN, BOLD, True)
    text(c, "LOCAL FRONT B", 392, 138, 9, GREEN, BOLD, True)
    marker(c, 57, 30, "S", GREEN, 11)
    arrow(c, 69, 33, 103, 62, GREEN, True)
    text(c, "Rejoin the edge, not the center of the team", 82, 25, 8.5, MUTED)
    rule(c, 263, 60, 263, 127)
    text(c, "Separate frames", 263, 49, 8, MUTED, FONT, True)


def actions(c, w):
    box(c, 19, 105, 123, 39, "Published primary", "stable offensive intent")
    box(c, 197, 105, 117, 39, "Temporary attack", "FSM-ready + accepted")
    box(c, 369, 105, 124, 39, "Return / reassess", "hit, expiry, invalid")
    arrow(c, 145, 125, 194, 125)
    arrow(c, 317, 125, 367, 125)
    box(c, 19, 28, 123, 39, "Direct or side threat", "no offensive retarget")
    box(c, 197, 28, 117, 39, "Face / block", "free defensive look")
    arrow(c, 145, 48, 194, 48, RED)
    text(c, "Defense does not rewrite the matrix.", 329, 46, 9, MUTED)


def measurements(c, w):
    text(c, "AI143  /  TEAM FOOTPRINT  /  PRE-FIX", 17, 154, 9, MUTED, BOLD)
    for i, (label, width, depth) in enumerate((("12 s", 12, 5), ("30 s", 32, 34), ("60 s", 40, 63))):
        x = 91 + i * 164
        c.setStrokeColor(GREEN)
        c.setFillColor(white)
        c.rect(x - width * 0.7, 48, width * 1.4, depth * 1.25, fill=1)
        text(c, label, x, 29, 10, INK, BOLD, True)
        text(c, f"~{width} m wide x {depth} m deep", x, 14, 8.5, MUTED, FONT, True)


FIGURES = {f.__name__: f for f in (overview, pipeline, pairing, decisions, movement, recovery, actions, measurements)}
BODY = ParagraphStyle("body", fontName=FONT, fontSize=11.25, leading=15.7, textColor=INK)
SUB = ParagraphStyle("sub", fontName=BOLD, fontSize=12, leading=15, textColor=GREEN)


def rich(md):
    md = html.escape(md)
    md = re.sub(r"`([^`]+)`", r'<font name="Courier" size="9">\1</font>', md)
    return re.sub(r"\*\*(.+?)\*\*", r"<b>\1</b>", md)


def render(source, output):
    markdown = source.read_text(encoding="utf-8")
    build = re.search(r"Debug build `([a-f0-9]+)`", markdown)
    stamp = f"   /   BUILD {build[1]}" if build else ""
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
            text(c, "CURRENT DESIGN   /   POST-AI143" + stamp, M, H - 123, 9.5, GREEN, BOLD)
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
        text(c, "EXAMPLEMOD   /   DESIGN SNAPSHOT   /   IN-GAME VALIDATION PENDING", M, 26, 8, MUTED, BOLD)
        text(c, f"{number:02d} / {len(pages):02d}", W - M - 42, 26, 8, MUTED, BOLD)
        c.showPage()
    c.save()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    render(args.source, args.output)
