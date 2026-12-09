# Local parser compatibility patch

Upstream: Comrak 1.3.0, https://github.com/kivikakk/comrak/tree/v1.3.0
Registry source revision is retained in .cargo_vcs_info.json; license in COPYING.
Only required library source, build script, manifests and provenance are copied.

Local delta: Parse.disable_html defaults false. handle_html_block returns false
when enabled; handle_pointy_brace returns literal '<' after both angle-autolink
recognizers and before HTML recognition. News rendering enables this flag to
match Markdig 1.4.0 DisableHtml, which removes HTML block and inline parsers:
https://github.com/xoofx/markdig/blob/1.4.0/src/Markdig/MarkdownExtensions.cs

This prevents quadratic repeated reparsing of formerly raw HTML blocks. Other
Comrak callers retain upstream defaults. No global cargo registry is modified.
