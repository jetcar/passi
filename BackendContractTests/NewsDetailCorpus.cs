namespace BackendContractTests;

// Literal wire expectations, frozen against the real .NET HTTP controller before Rust implementation.
// Do not compute expected HTML with the production Markdown renderer.
internal static class NewsDetailCorpus
{
    internal sealed record Entry(string Name, string Markdown, string Html);
    internal static readonly Entry[] Cases = [
        new("Empty", "", ""),
        new("ParagraphUnicode", "Hello é😀 & <world>\nsecond line", "<p>Hello é😀 &amp; &lt;world&gt;\nsecond line</p>\n"),
        new("Heading", "# Title\n\n## Subtitle", "<h1>Title</h1>\n<h2>Subtitle</h2>\n"),
        new("Emphasis", "**bold** *em* ~~gone~~", "<p><strong>bold</strong> <em>em</em> <del>gone</del></p>\n"),
        new("Extras", "++added++ ==marked== ~sub~ ^super^", "<p><ins>added</ins> <mark>marked</mark> <sub>sub</sub> <sup>super</sup></p>\n"),
        new("Lists", "- one\n- two\n\n1. first\n2. second", "<ul>\n<li>one</li>\n<li>two</li>\n</ul>\n<ol>\n<li>first</li>\n<li>second</li>\n</ol>\n"),
        new("QuoteRule", "> quoted\n\n---", "<blockquote>\n<p>quoted</p>\n</blockquote>\n<hr />\n"),
        new("Code", "`<x>&`\n\n```js\nalert('<x>');\n```", "<p><code>&lt;x&gt;&amp;</code></p>\n<pre><code class=\"language-js\">alert('&lt;x&gt;');\n</code></pre>\n"),
        new("HtmlEscaped", "<script>alert(1)</script> <img src=x onerror=alert(1)>\n\n<!-- hidden -->", "<p>&lt;script&gt;alert(1)&lt;/script&gt; &lt;img src=x onerror=alert(1)&gt;</p>\n<p>&lt;!-- hidden --&gt;</p>\n"),
        new("HttpLink", "[site](https://example.test/a?x=1&y=2 \"title\")", "<p><a href=\"https://example.test/a?x=1&amp;y=2\" rel=\"noopener noreferrer nofollow\" title=\"title\">site</a></p>\n"),
        new("RelativeLinks", "[root](/a) [fragment](#here) [query](?a:b) [relative](a/b:c)", "<p><a href=\"/a\">root</a> <a href=\"#here\">fragment</a> <a href=\"?a:b\">query</a> <a href=\"a/b:c\">relative</a></p>\n"),
        new("MailAndProtocolRelative", "[mail](mailto:a@example.test) [cdn](//example.test/a)", "<p><a href=\"mailto:a@example.test\">mail</a> <a href=\"//example.test/a\">cdn</a></p>\n"),
        new("UnsafeJavascript", "[x](javascript:alert(1)) [mixed](JaVaScRiPt:alert(2))", "<p><a href=\"#\">x</a> <a href=\"#\">mixed</a></p>\n"),
        new("UnsafeOtherSchemes", "[data](data:text/html;base64,QQ==) [vb](vbscript:msgbox) [file](file:///tmp/x)", "<p><a href=\"#\">data</a> <a href=\"#\">vb</a> <a href=\"#\">file</a></p>\n"),
        new("EntityScheme", "[x](jav&#x61;script:alert(1))", "<p><a href=\"#\">x</a></p>\n"),
        new("Images", "![alt](https://example.test/i.png \"image\") ![bad](javascript:alert(1))", "<p><img src=\"https://example.test/i.png\" alt=\"alt\" title=\"image\" /> <img src=\"#\" alt=\"bad\" /></p>\n"),
        new("ReferenceLink", "[site][ref]\n\n[ref]: https://example.test \"ref title\"", "<p><a href=\"https://example.test\" rel=\"noopener noreferrer nofollow\" title=\"ref title\">site</a></p>\n"),
        new("AngleAutolinks", "<https://example.test/a> <a@example.test>", "<p><a href=\"https://example.test/a\">https://example.test/a</a> <a href=\"mailto:a@example.test\">a@example.test</a></p>\n"),
        new("UnsafeAngleAutolink", "<javascript:alert(1)>", "<p>javascript:alert(1)</p>\n"),
        new("BareAutolinks", "Visit https://example.test/a and user@example.test.", "<p>Visit <a href=\"https://example.test/a\" rel=\"noopener noreferrer nofollow\">https://example.test/a</a> and user@example.test.</p>\n"),
        new("HardBreak", "one  \ntwo\\\nthree", "<p>one<br />\ntwo<br />\nthree</p>\n"),
        new("EscapesEntities", "\\*literal\\* &copy; &quot; &#x1F600;", "<p>*literal* © &quot; 😀</p>\n"),
        new("Table", "| A | B |\n| :-- | --: |\n| x | **y** |", "<table>\n<thead>\n<tr>\n<th style=\"text-align: left;\">A</th>\n<th style=\"text-align: right;\">B</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td style=\"text-align: left;\">x</td>\n<td style=\"text-align: right;\"><strong>y</strong></td>\n</tr>\n</tbody>\n</table>\n"),
        new("Tasks", "- [x] done\n- [ ] pending", "<ul class=\"contains-task-list\">\n<li class=\"task-list-item\"><input disabled=\"disabled\" type=\"checkbox\" checked=\"checked\" /> done</li>\n<li class=\"task-list-item\"><input disabled=\"disabled\" type=\"checkbox\" /> pending</li>\n</ul>\n"),
        new("Nested", "- **bold**\n  - nested `x`\n\n> [quote](https://example.test)", "<ul>\n<li><strong>bold</strong>\n<ul>\n<li>nested <code>x</code></li>\n</ul>\n</li>\n</ul>\n<blockquote>\n<p><a href=\"https://example.test\" rel=\"noopener noreferrer nofollow\">quote</a></p>\n</blockquote>\n"),
        new("UpperHttp", "[upper](HTTPS://example.test)", "<p><a href=\"HTTPS://example.test\" rel=\"noopener noreferrer nofollow\">upper</a></p>\n"),
        new("WhitespaceDestination", "[empty]() [space](< >)", "<p><a href=\"\">empty</a> <a href=\"%20\">space</a></p>\n"),
        new("ImageAltEscaping", "![**bold** & \"quote\"](/image)", "<p><img src=\"/image\" alt=\"bold &amp; &quot;quote&quot;\" /></p>\n"),
        new("MultilineRawSvg", "<div onclick=\"alert(1)\">\n<svg onload='alert(2)'><script>alert(3)</script></svg>\n</div>\n\n</p><img src=x onerror=alert(4)>", "<p>&lt;div onclick=&quot;alert(1)&quot;&gt;\n&lt;svg onload='alert(2)'&gt;&lt;script&gt;alert(3)&lt;/script&gt;&lt;/svg&gt;\n&lt;/div&gt;</p>\n<p>&lt;/p&gt;&lt;img src=x onerror=alert(4)&gt;</p>\n"),
        new("RichLinkTitle", "[quote](https://example.test/a?x=&quot;y&quot;&z=&#39;q&#39; \"a &quot;title&quot; &amp; 'single'\")", "<p><a href=\"https://example.test/a?x=%22y%22&amp;z=%27q%27\" rel=\"noopener noreferrer nofollow\" title=\"a &quot;title&quot; &amp; 'single'\">quote</a></p>\n"),
        new("RichImageTitle", "![a &quot;quote&quot; &amp; <tag>](/image?a=1&b=2 \"title &quot;x&quot; &amp; &#39;y&#39;\")", "<p><img src=\"/image?a=1&amp;b=2\" alt=\"a &quot;quote&quot; &amp; &lt;tag&gt;\" title=\"title &quot;x&quot; &amp; 'y'\" /></p>\n"),
        new("EntityColonAndBackslash", "[colon](javascript&#58;alert(1)) [slash](java\\script:alert(2)) [escaped](javascript\\:alert(3))", "<p><a href=\"#\">colon</a> <a href=\"#\">slash</a> <a href=\"#\">escaped</a></p>\n"),
        new("EntityControls", "[tab](java&#9;script:alert(1)) [newline](java&#10;script:alert(2)) [leading](<&#32;javascript:alert(3)>)", "<p><a href=\"#\">tab</a> <a href=\"#\">newline</a> <a href=\"#\">leading</a></p>\n")
    ];
}
