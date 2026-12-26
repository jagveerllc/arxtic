# Web page fixtures

Hand-written HTML modelled on the structure of real pages (blog posts, pricing pages, changelogs, reference docs,
news front pages, product pages, encyclopedia articles). They are not copies of any site. `WebPageExtractorTests`
checks what the extractor keeps and drops for each one. `noise-*.html` are one article with markup that changes
between page loads (nonces, tokens, ads, class names) and, in `noise-edited.html`, one real text edit.
