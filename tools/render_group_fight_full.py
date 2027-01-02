"""Render the full design with a cover, linked contents and PDF bookmarks."""

import argparse
import html
import os
import re
from pathlib import Path

from reportlab.lib.colors import HexColor
from reportlab.lib.pagesizes import letter
from reportlab.lib.styles import ParagraphStyle
from reportlab.pdfbase import pdfmetrics
from reportlab.pdfbase.ttfonts import TTFont
from reportlab.platypus import (
    BaseDocTemplate, Frame, NextPageTemplate, PageBreak, PageTemplate,
    Paragraph,
)
from reportlab.platypus.tableofcontents import TableOfContents


SRC = Path(__file__).resolve().parents[1] / "research/40_group_fight_full_design.md"
if not SRC.exists():
    SRC = Path(__file__).resolve().parents[1] / "docs/40_group_fight_full_design.md"
OUT = Path.home() / "Downloads/CombatAI_Group_Fight_Design.pdf"
W, H = letter
MARGIN = 65
PAPER = HexColor("#FBF7EF")
INK = HexColor("#172A22")
GREEN = HexColor("#205243")
MUTED = HexColor("#53635A")
GOLD = HexColor("#E9BC63")
LINE = HexColor("#D6D9CB")
BODY, BOLD, LABEL = "Times-Roman", "Times-Bold", "Helvetica-Bold"

fonts = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts"
font_files = (
    ("Georgia", "georgia.ttf"), ("Georgia-Bold", "georgiab.ttf"),
    ("Georgia-Italic", "georgiai.ttf"), ("Georgia-BoldItalic", "georgiaz.ttf"),
    ("Segoe", "segoeui.ttf"), ("Segoe-Bold", "segoeuib.ttf"),
)
if all((fonts / file).is_file() for _, file in font_files):
    for name, file in font_files:
        pdfmetrics.registerFont(TTFont(name, str(fonts / file)))
    pdfmetrics.registerFontFamily(
        "Georgia", normal="Georgia", bold="Georgia-Bold",
        italic="Georgia-Italic", boldItalic="Georgia-BoldItalic",
    )
    BODY, BOLD, LABEL = "Georgia", "Georgia-Bold", "Segoe-Bold"

STYLES = {
    "body": ParagraphStyle(
        "body", fontName=BODY, fontSize=11.25, leading=14.7,
        textColor=INK, spaceAfter=8,
    ),
    "part": ParagraphStyle(
        "part", fontName=BOLD, fontSize=27, leading=33,
        textColor=INK, spaceAfter=15, keepWithNext=True,
    ),
    "label": ParagraphStyle(
        "label", fontName=LABEL, fontSize=10, leading=15,
        textColor=GREEN, spaceAfter=7, keepWithNext=True,
    ),
    "section": ParagraphStyle(
        "section", fontName=LABEL, fontSize=15, leading=19,
        textColor=INK, spaceBefore=12, spaceAfter=8, keepWithNext=True,
    ),
    "bullet": ParagraphStyle(
        "bullet", fontName=BODY, fontSize=11.25, leading=14.7,
        textColor=INK, leftIndent=19, bulletIndent=2,
        bulletFontName=BODY, spaceAfter=6,
    ),
    "toc": ParagraphStyle(
        "toc", fontName=BODY, fontSize=12, leading=18,
        textColor=INK, spaceBefore=10,
    ),
}


def rich(text):
    text = html.escape(text, quote=False)
    text = re.sub(r"\*\*(.+?)\*\*", r"<b>\1</b>", text)
    text = re.sub(r"(?<!\*)\*([^*]+)\*(?!\*)", r"<i>\1</i>", text)
    return re.sub(r"`([^`]+)`", r'<font face="Courier">\1</font>', text)


def blocks(source):
    """Join wrapped Markdown paragraphs without losing list continuations."""
    pending, marker = [], None
    for raw in [*source.splitlines(), ""]:
        line = raw.strip()
        heading = re.match(r"^(#{1,2}) (.+)$", raw)
        item = re.match(r"^(-|\d+\.) (.+)$", raw)
        if not line or line == "---" or heading or item:
            if pending:
                yield ("bullet", (marker, " ".join(pending))) if marker else ("body", " ".join(pending))
                pending, marker = [], None
            if heading:
                yield ("heading", (len(heading[1]), heading[2]))
            elif item:
                marker = "\u2022" if item[1] == "-" else item[1]
                pending.append(item[2])
            continue
        pending.append(line)


def page_art(canvas, doc):
    canvas.saveState()
    canvas.setFillColor(PAPER)
    canvas.rect(0, 0, W, H, fill=1, stroke=0)
    if doc.page == 1:
        canvas.setFillColor(GREEN)
        canvas.rect(0, H - 255, W, 255, fill=1, stroke=0)
        canvas.setFillColor(PAPER)
        canvas.setFont(LABEL, 9)
        canvas.drawString(MARGIN, H - 55, "DESIGN REFERENCE   /   MOUNT & BLADE II: BANNERLORD")
        canvas.setFont(BOLD, 50)
        canvas.drawString(MARGIN, H - 125, "CombatAI")
        canvas.setFont(BOLD, 45)
        canvas.drawString(MARGIN, H - 183, "Group Combat")
        canvas.setFont(LABEL, 11)
        canvas.setFillColor(GOLD)
        canvas.drawString(MARGIN + 2, H - 220, "COMPLETE DESIGN")
    else:
        canvas.setFillColor(GREEN)
        canvas.setFont(LABEL, 9)
        canvas.drawString(MARGIN, H - 43, "COMBATAI   /   GROUP COMBAT DESIGN")
        if doc.page > 2:
            canvas.drawRightString(W - MARGIN, H - 43, "Contents")
            canvas.linkRect("", "contents", (W - MARGIN - 48, H - 47, W - MARGIN, H - 31))
        canvas.setStrokeColor(LINE)
        canvas.line(MARGIN, 48, W - MARGIN, 48)
    canvas.setFont(LABEL, 8)
    canvas.setFillColor(MUTED)
    canvas.drawString(MARGIN, 30, f"BUILD {doc.build_id}   /   DESIGN REFERENCE")
    canvas.drawRightString(W - MARGIN, 30, f"{doc.page:02d}")
    canvas.restoreState()


class DesignDocument(BaseDocTemplate):
    def __init__(self, output, build_id):
        super().__init__(
            str(output), pagesize=letter, leftMargin=MARGIN, rightMargin=MARGIN,
            topMargin=80, bottomMargin=65, title="CombatAI Group Combat - Complete Design",
            author="CombatAI", subject=f"Managed infantry group combat, build {build_id} (8523f2fd baseline)",
        )
        self.build_id = build_id
        cover = Frame(MARGIN, 60, W - 2 * MARGIN, H - 340, id="cover",
                      leftPadding=0, rightPadding=0, topPadding=0, bottomPadding=0)
        body = Frame(MARGIN, 65, self.width, self.height, id="body",
                     leftPadding=0, rightPadding=0, topPadding=0, bottomPadding=0)
        self.addPageTemplates([
            PageTemplate(id="cover", frames=cover, onPage=page_art),
            PageTemplate(id="body", frames=body, onPage=page_art),
        ])

    def afterFlowable(self, flowable):
        if not hasattr(flowable, "bookmark"):
            return
        key, title, level, contents = flowable.bookmark
        self.canv.bookmarkPage(key)
        self.canv.addOutlineEntry(title, key, level)
        if contents:
            self.notify("TOCEntry", (0, rich(title), self.page, key))


def heading(text, style, key, level=0, contents=False, title=None):
    paragraph = Paragraph(rich(text), STYLES[style])
    paragraph.bookmark = (key, title or text, level, contents)
    return paragraph


def build(source=SRC, output=OUT):
    text = source.read_text(encoding="utf-8-sig")
    match = re.search(r"Installed build: ([0-9a-f]{8})", text)
    if not match:
        raise ValueError("The design must identify its installed build.")
    entries = list(blocks(text))
    start = next(i for i, (kind, value) in enumerate(entries)
                 if kind == "heading" and value[1].startswith("PART "))
    story = []

    def append(kind, value):
        if kind == "body":
            story.append(Paragraph(rich(value), STYLES["body"]))
        elif kind == "bullet":
            marker, body = value
            story.append(Paragraph(rich(body), STYLES["bullet"], bulletText=marker))

    for kind, value in entries[1:start]:
        if kind == "heading":
            story.append(Paragraph(rich(value[1]), STYLES["section"]))
        else:
            append(kind, value)
    story.extend([NextPageTemplate("body"), PageBreak()])
    story.append(Paragraph("READING MAP", STYLES["label"]))
    story.append(heading("Contents", "part", "contents"))
    story.append(Paragraph(
        "Select a part to jump to it. Individual sections are also available in the PDF bookmarks.",
        STYLES["body"],
    ))
    toc = TableOfContents()
    toc.levelStyles = [STYLES["toc"]]
    toc.dotsMinLevel = 0
    story.append(toc)

    for index, (kind, value) in enumerate(entries[start:], start):
        if kind != "heading":
            append(kind, value)
            continue
        level, title = value
        if level == 1:
            part, name = re.split(r"\s+[\u2014\u2013-]\s+", title, maxsplit=1)
            story.extend([PageBreak(), Paragraph(rich(part), STYLES["label"])])
            story.append(heading(name, "part", f"part-{index}", contents=True,
                                 title=f"{part[5:]}   {name}"))
        else:
            story.append(heading(title, "section", f"section-{index}", level=1))
    DesignDocument(output, match[1]).multiBuild(story)
    print("Wrote", output)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", nargs="?", type=Path, default=SRC)
    parser.add_argument("output", nargs="?", type=Path, default=OUT)
    args = parser.parse_args()
    build(args.source, args.output)
