"""Render research/40_group_fight_full_design.md into a single detailed PDF.

Flowing-text layout: headings, prose, bullets, bold/italic inline markup.
Output: C:/Users/keshw/Downloads/CombatAI_Group_Fight_Design.pdf
"""
import re
import sys
from reportlab.lib.pagesizes import letter
from reportlab.lib.units import inch
from reportlab.lib.colors import HexColor
from reportlab.lib.styles import ParagraphStyle
from reportlab.lib.enums import TA_LEFT
from reportlab.platypus import (BaseDocTemplate, PageTemplate, Frame,
                                Paragraph, Spacer, HRFlowable, PageBreak)

SRC = 'C:/Users/keshw/source/repos/ExampleMod/research/40_group_fight_full_design.md'
OUT = 'C:/Users/keshw/Downloads/CombatAI_Group_Fight_Design.pdf'

INK = HexColor('#1a1a2e')
ACCENT = HexColor('#8b2500')
RULE = HexColor('#8b2500')
GRAY = HexColor('#555566')

def esc(t):
    t = t.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
    t = re.sub(r'\*\*(.+?)\*\*', r'<b>\1</b>', t)
    t = re.sub(r'\*(.+?)\*', r'<i>\1</i>', t)
    return t

styles = {
    'title': ParagraphStyle('title', fontName='Helvetica-Bold', fontSize=22,
                            leading=27, textColor=INK, spaceAfter=6),
    'subtitle': ParagraphStyle('subtitle', fontName='Helvetica-Oblique',
                               fontSize=11, leading=15, textColor=GRAY,
                               spaceAfter=14),
    'part': ParagraphStyle('part', fontName='Helvetica-Bold', fontSize=16,
                           leading=20, textColor=ACCENT, spaceBefore=10,
                           spaceAfter=6),
    'h2': ParagraphStyle('h2', fontName='Helvetica-Bold', fontSize=12.5,
                         leading=16, textColor=INK, spaceBefore=12,
                         spaceAfter=5),
    'body': ParagraphStyle('body', fontName='Helvetica', fontSize=9.5,
                           leading=13.5, textColor=INK, alignment=TA_LEFT,
                           spaceAfter=6),
    'bullet': ParagraphStyle('bullet', fontName='Helvetica', fontSize=9.5,
                             leading=13.5, textColor=INK, leftIndent=18,
                             bulletIndent=6, spaceAfter=3.5),
    'subbullet': ParagraphStyle('subbullet', fontName='Helvetica', fontSize=9.5,
                                leading=13.5, textColor=INK, leftIndent=34,
                                bulletIndent=22, spaceAfter=3),
}

def header_footer(canvas, doc):
    canvas.saveState()
    canvas.setFont('Helvetica', 7.5)
    canvas.setFillColor(GRAY)
    canvas.drawString(0.9 * inch, 0.55 * inch,
                      'CombatAI — Group Combat Design')
    canvas.drawRightString(letter[0] - 0.9 * inch, 0.55 * inch,
                           'page %d' % doc.page)
    canvas.setStrokeColor(RULE)
    canvas.setLineWidth(0.4)
    canvas.line(0.9 * inch, 0.72 * inch, letter[0] - 0.9 * inch, 0.72 * inch)
    canvas.restoreState()

def build():
    lines = open(SRC, encoding='utf-8').read().split('\n')
    story = []
    para = []
    bullet = []

    def flush_bullet():
        if bullet:
            text = ' '.join(x.strip() for x in bullet).strip()
            bullet.clear()
            story.append(Paragraph(esc(text), styles['bullet'],
                                   bulletText='•'))

    def flush():
        flush_bullet()
        if not para:
            return
        text = ' '.join(x.strip() for x in para).strip()
        para.clear()
        if text:
            story.append(Paragraph(esc(text), styles['body']))

    first_h1_done = False
    for raw in lines:
        line = raw.rstrip()
        if not line.strip():
            flush()
            continue
        if line.startswith('# ') and not line.startswith('## '):
            flush()
            title = line[2:].strip()
            if title.startswith('PART'):
                story.append(Spacer(1, 8))
                story.append(HRFlowable(width='100%', thickness=1.2,
                                        color=RULE, spaceAfter=6))
                story.append(Paragraph(esc(title), styles['part']))
            elif not first_h1_done:
                story.append(Paragraph(esc(title), styles['title']))
                first_h1_done = True
            else:
                story.append(Paragraph(esc(title), styles['part']))
            continue
        if line.startswith('## '):
            flush()
            story.append(Paragraph(esc(line[3:].strip()), styles['h2']))
            continue
        if line.strip() == '---':
            flush()
            story.append(Spacer(1, 4))
            story.append(HRFlowable(width='100%', thickness=0.5,
                                    color=RULE, spaceBefore=2, spaceAfter=4))
            continue
        stripped = line.strip()
        if stripped.startswith('- '):
            flush()
            bullet.append(stripped[2:])
            continue
        if line.startswith('  ') and bullet:
            # continuation of the current bullet's wrapped text
            bullet.append(stripped)
            continue
        # a plain text line: ends any pending bullet, but accumulates into
        # the current paragraph (wrapped source lines join into one para)
        flush_bullet()
        para.append(line)
    flush()

    doc = BaseDocTemplate(OUT, pagesize=letter,
                          leftMargin=0.9 * inch, rightMargin=0.9 * inch,
                          topMargin=0.8 * inch, bottomMargin=0.9 * inch,
                          title='CombatAI Group Combat Design',
                          author='CombatAI project')
    frame = Frame(doc.leftMargin, doc.bottomMargin, doc.width, doc.height,
                  id='main')
    doc.addPageTemplates([PageTemplate(id='all', frames=[frame],
                                       onPage=header_footer)])
    doc.build(story)
    print('wrote', OUT)

if __name__ == '__main__':
    build()
