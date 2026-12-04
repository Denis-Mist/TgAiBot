PDF versions of the two sample documents (`knowledge/samples`), created with LibreOffice headless:

    soffice --headless --convert-to pdf --outdir . Менеджмент_организации_буклет2027.docx "Презентации_ОП_для раздатки.pptx"

Used by `FormatParityTests` to check that the bot behaves the same for MD, DOCX+PPTX and PDF knowledge bases.
Layout notes: LibreOffice renders the DOCX booklet on 4 A4-landscape pages (Word: 2 pages) and the text boxes of the
right column overlap in the PDF itself, so the PDF text of that column is garbled at the source.
