"""Makes build/screenshot-sample.pdf, the document the Screenshots workflow opens.

Needs PyMuPDF and two fonts: a Devanagari TrueType font (for example Noto Sans Devanagari) and a
CJK font (for example WenQuanYi Zen Hei). Pass their paths:
    python make-screenshot-sample.py <devanagari.ttf> <cjk.ttc> [out.pdf]
"""
import sys
import pymupdf
DEVA, CJK = sys.argv[1], sys.argv[2]
OUT = sys.argv[3] if len(sys.argv) > 3 else "screenshot-sample.pdf"
doc = pymupdf.open()
css = """
@font-face {font-family: deva; src: url(d.ttf);}
@font-face {font-family: cjk; src: url(wqy.ttc);}
body {font-family: sans-serif; color:#1f2937; font-size:11pt; line-height:1.45}
h1 {color:#0f766e; font-size:26pt; margin:0 0 4pt 0}
h2 {color:#134e4a; font-size:15pt; margin:16pt 0 6pt 0}
.sub {color:#6b7280; font-size:11pt}
table {border-collapse:collapse; width:100%}
th {background:#0f766e; color:white; text-align:left; padding:5pt}
td {border-bottom:1px solid #d1d5db; padding:5pt}
.ne {font-family: deva} .ja {font-family: cjk}
.box {background:#f0fdfa; border:1px solid #99f6e4; padding:8pt}
"""
arch = pymupdf.Archive()
arch.add(open(DEVA,'rb').read(), 'd.ttf')
arch.add(open(CJK,'rb').read(), 'wqy.ttc')
pages = [
"""<h1>Clinic Services Agreement</h1><p class="sub">Kathmandu Counselling Centre &middot; Prepared 11 December 2026 &middot; Reference SA-2026-114</p>
<h2>1. Summary</h2><p>This agreement covers twelve weeks of counselling services, intake assessments and written reports. All client records are prepared, signed and stored on the centre's own computers. No document is sent to an outside service for editing, conversion or signing.</p>
<h2>2. Schedule and fees</h2>
<table><tr><th>Service</th><th>Sessions</th><th>Rate (NPR)</th><th>Total (NPR)</th></tr>
<tr><td>Intake assessment</td><td>1</td><td>3,500</td><td>3,500</td></tr>
<tr><td>Individual counselling</td><td>10</td><td>2,500</td><td>25,000</td></tr>
<tr><td>Progress report</td><td>2</td><td>1,500</td><td>3,000</td></tr>
<tr><td><b>Total</b></td><td><b>13</b></td><td></td><td><b>31,500</b></td></tr></table>
<h2>3. Records</h2><p>Scanned consent forms are compressed and converted to searchable text with on-device OCR, then filed with the client's case notes.</p>
<div class="box">Signed copies carry a certification stamp with the reviewer's name, the date and a page number on every page.</div>""",
"""<h2>4. Languages</h2><p>Forms are accepted in the client's preferred language. The same file can mix scripts:</p>
<p class="ne">नेपाली: सेवा सम्झौता, परामर्श र मूल्याङ्कन प्रतिवेदन।</p>
<p class="ja">日本語：カウンセリングサービス契約書と評価報告書。</p>
<p>Espa&ntilde;ol: Contrato de servicios de orientaci&oacute;n y sesiones de evaluaci&oacute;n.</p>
<h2>5. Responsibilities</h2><p>The centre keeps each record for seven years. Clients may ask for a copy of any report at any time, and may ask for corrections in writing.</p>
<h2>6. Signatures</h2><p>Client: ______________________ &nbsp;&nbsp; Date: ____________</p><p>Counsellor: ___________________ &nbsp;&nbsp; Date: ____________</p>""",
"""<h2>Appendix A. Session log</h2>
<table><tr><th>Week</th><th>Date</th><th>Focus</th></tr>
<tr><td>1</td><td>6 Jan 2027</td><td>Intake and goals</td></tr><tr><td>2</td><td>13 Jan 2027</td><td>Sleep and routine</td></tr>
<tr><td>3</td><td>20 Jan 2027</td><td>Stress at work</td></tr><tr><td>4</td><td>27 Jan 2027</td><td>Family communication</td></tr>
<tr><td>5</td><td>3 Feb 2027</td><td>Review and next steps</td></tr></table>
<p class="sub">This sample document was made for StealthPDF screenshots. Names and figures are invented.</p>"""]
for html in pages:
    page = doc.new_page(width=595, height=842)
    page.insert_htmlbox(pymupdf.Rect(60, 60, 535, 790), html, css=css, archive=arch)
doc.subset_fonts()
doc.set_metadata({"title":"Clinic Services Agreement (sample)","author":"StealthPDF"})
doc.save(OUT, garbage=4, deflate=True)
