//! AST-based rendering for the news Markdown pipeline. No raw HTML is emitted.
use comrak::{
    Arena, Options,
    nodes::{ListType, Node, NodeValue, TableAlignment},
    parse_document,
};

pub(crate) fn render(markdown: &str) -> String {
    let mut options = Options::default();
    options.extension.table = true;
    options.extension.tasklist = true;
    options.extension.autolink = true;
    options.extension.strikethrough = true;
    options.extension.subscript = true;
    options.extension.superscript = true;
    options.extension.insert = true;
    options.extension.highlight = true;
    options.parse.disable_html = true;
    let source = markdown.replace("\r\n", "\n").replace('\r', "\n");
    let arena = Arena::new();
    let root = parse_document(&arena, &source, &options);
    let offsets = line_offsets(&source);
    let mut out = String::new();
    emit(root, &source, &offsets, &mut out);
    out
}
fn line_offsets(source: &str) -> Vec<usize> {
    std::iter::once(0)
        .chain(source.match_indices('\n').map(|(i, _)| i + 1))
        .collect()
}
fn escape(s: &str) -> String {
    s.replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
}
fn safe(url: &str) -> bool {
    let s = url.trim();
    let Some(colon) = s.find(':') else {
        return true;
    };
    if colon == 0 || s.find(['/', '?', '#']).is_some_and(|p| p < colon) {
        return true;
    }
    matches!(
        s[..colon].to_ascii_lowercase().as_str(),
        "http" | "https" | "mailto"
    )
}
fn href(url: &str) -> String {
    let mut out = String::new();
    for b in url.bytes() {
        if b <= 0x20 || b >= 0x7f || b == 39 || matches!(b, b'"' | b'<' | b'>' | b'`') {
            out.push_str(&format!("%{b:02X}"))
        } else {
            out.push(b as char)
        }
    }
    escape(&out)
}
fn plain(node: Node<'_>, out: &mut String) {
    match &node.data().value {
        NodeValue::Text(s) => out.push_str(s),
        NodeValue::Code(c) => out.push_str(&c.literal),
        NodeValue::SoftBreak | NodeValue::LineBreak => out.push(' '),
        _ => {
            for child in node.children() {
                plain(child, out)
            }
        }
    }
}
fn children<'a>(node: Node<'a>, source: &str, offsets: &[usize], out: &mut String) {
    for child in node.children() {
        emit(child, source, offsets, out)
    }
}
fn wrap<'a>(node: Node<'a>, tag: &str, source: &str, offsets: &[usize], out: &mut String) {
    out.push_str(&format!("<{tag}>"));
    children(node, source, offsets, out);
    out.push_str(&format!("</{tag}>"));
}
fn emit<'a>(node: Node<'a>, source: &str, offsets: &[usize], out: &mut String) {
    let data = node.data();
    match &data.value {
        NodeValue::Document => children(node, source, offsets, out),
        NodeValue::Text(s) => out.push_str(&escape(s)),
        NodeValue::SoftBreak => out.push('\n'),
        NodeValue::LineBreak => out.push_str("<br />\n"),
        NodeValue::Paragraph => {
            let tight = node
                .parent()
                .and_then(|p| p.parent())
                .is_some_and(|p| matches!(&p.data().value,NodeValue::List(l) if l.tight));
            if !tight {
                out.push_str("<p>")
            }
            children(node, source, offsets, out);
            if !tight {
                out.push_str("</p>\n")
            } else if node.next_sibling().is_some() {
                out.push('\n')
            }
        }
        NodeValue::Heading(h) => {
            wrap(node, &format!("h{}", h.level), source, offsets, out);
            out.push('\n')
        }
        NodeValue::BlockQuote => {
            out.push_str("<blockquote>\n");
            children(node, source, offsets, out);
            out.push_str("</blockquote>\n")
        }
        NodeValue::ThematicBreak(_) => out.push_str("<hr />\n"),
        NodeValue::Emph(_) => wrap(node, "em", source, offsets, out),
        NodeValue::Strong(_) => wrap(node, "strong", source, offsets, out),
        NodeValue::Strikethrough(_) => wrap(node, "del", source, offsets, out),
        NodeValue::Subscript => wrap(node, "sub", source, offsets, out),
        NodeValue::Superscript => wrap(node, "sup", source, offsets, out),
        NodeValue::Insert => wrap(node, "ins", source, offsets, out),
        NodeValue::Highlight => wrap(node, "mark", source, offsets, out),
        NodeValue::Code(c) => out.push_str(&format!("<code>{}</code>", escape(&c.literal))),
        NodeValue::CodeBlock(c) => {
            out.push_str("<pre><code");
            if let Some(lang) = c.info.split_whitespace().next() {
                out.push_str(&format!(" class=\"language-{}\"", escape(lang)))
            }
            out.push('>');
            out.push_str(&escape(&c.literal));
            out.push_str("</code></pre>\n");
        }
        NodeValue::List(l) => {
            let tag = if l.list_type == ListType::Ordered {
                "ol"
            } else {
                "ul"
            };
            out.push_str(&format!("<{tag}"));
            if l.list_type == ListType::Ordered && l.start != 1 {
                out.push_str(&format!(" start=\"{}\"", l.start))
            }
            if node
                .children()
                .any(|c| matches!(c.data().value, NodeValue::TaskItem(_)))
            {
                out.push_str(" class=\"contains-task-list\"")
            }
            out.push_str(">\n");
            children(node, source, offsets, out);
            out.push_str(&format!("</{tag}>\n"));
        }
        NodeValue::Item(_) | NodeValue::TaskItem(_) => {
            if let NodeValue::TaskItem(task) = &data.value {
                out.push_str(
                    "<li class=\"task-list-item\"><input disabled=\"disabled\" type=\"checkbox\"",
                );
                if task.symbol.is_some() {
                    out.push_str(" checked=\"checked\"")
                }
                out.push_str(" /> ")
            } else {
                out.push_str("<li>")
            }
            children(node, source, offsets, out);
            out.push_str("</li>\n");
        }
        NodeValue::Link(link) | NodeValue::Image(link) => {
            let image = matches!(data.value, NodeValue::Image(_));
            let start = offsets
                .get(data.sourcepos.start.line.saturating_sub(1))
                .copied()
                .unwrap_or(0)
                + data.sourcepos.start.column.saturating_sub(1);
            let first = source.as_bytes().get(start).copied();
            let angle = first == Some(b'<');
            let bare_email =
                !image && first != Some(b'[') && !angle && link.url.starts_with("mailto:");
            if bare_email || (angle && !safe(&link.url)) {
                children(node, source, offsets, out);
                return;
            }
            let end = offsets
                .get(data.sourcepos.end.line.saturating_sub(1))
                .copied()
                .unwrap_or(0)
                + data.sourcepos.end.column;
            let original = source.get(start..end).unwrap_or("");
            // CommonMark trims destination whitespace; Markdig preserves literal
            // whitespace inside angle-delimited inline destinations.
            let restored = original
                .rsplit_once("](")
                .and_then(|(_, tail)| tail.trim_start().strip_prefix('<'))
                .and_then(|tail| tail.split_once('>'))
                .map(|(raw, _)| {
                    let left = raw.len() - raw.trim_start().len();
                    let right = raw.len() - raw.trim_end().len();
                    if raw.trim().is_empty() {
                        raw.to_owned()
                    } else {
                        format!("{}{}{}", &raw[..left], link.url, &raw[raw.len() - right..])
                    }
                });
            let destination = restored.as_deref().unwrap_or(&link.url);
            let url = if safe(destination) { destination } else { "#" };
            out.push_str(if image { "<img src=\"" } else { "<a href=\"" });
            out.push_str(&href(url));
            out.push('"');
            if image {
                let mut alt = String::new();
                plain(node, &mut alt);
                out.push_str(&format!(" alt=\"{}\"", escape(&alt)))
            } else if !angle
                && url::Url::parse(url).is_ok_and(|u| matches!(u.scheme(), "http" | "https"))
            {
                out.push_str(" rel=\"noopener noreferrer nofollow\"")
            }
            if !link.title.is_empty() {
                out.push_str(&format!(" title=\"{}\"", escape(&link.title)))
            }
            if image {
                out.push_str(" />")
            } else {
                out.push('>');
                children(node, source, offsets, out);
                out.push_str("</a>")
            }
        }
        NodeValue::Table(t) => {
            out.push_str("<table>\n<thead>\n");
            let mut body = false;
            for row in node.children() {
                let header = matches!(&row.data().value,NodeValue::TableRow(r) if r.header);
                if !header && !body {
                    out.push_str("</thead>\n<tbody>\n");
                    body = true
                }
                out.push_str("<tr>\n");
                for (i, cell) in row.children().enumerate() {
                    let tag = if header { "th" } else { "td" };
                    out.push_str(&format!("<{tag}"));
                    let align = match t.alignments.get(i) {
                        Some(TableAlignment::Left) => Some("left"),
                        Some(TableAlignment::Center) => Some("center"),
                        Some(TableAlignment::Right) => Some("right"),
                        _ => None,
                    };
                    if let Some(a) = align {
                        out.push_str(&format!(" style=\"text-align: {a};\""))
                    }
                    out.push('>');
                    children(cell, source, offsets, out);
                    out.push_str(&format!("</{tag}>\n"));
                }
                out.push_str("</tr>\n");
            }
            out.push_str(if body {
                "</tbody>\n</table>\n"
            } else {
                "</thead>\n</table>\n"
            });
        }
        // Unenabled extensions cannot generate markup, even if a future parser adds nodes.
        _ => children(node, source, offsets, out),
    }
}

#[cfg(test)]
mod tests {
    use super::render;
    #[test]
    fn html_is_reparsed_without_reinterpreting_code_or_autolinks() {
        assert_eq!(
            render("<div>**bold** `<x>`</div>\n\n<https://example.test>"),
            "<p>&lt;div&gt;<strong>bold</strong> <code>&lt;x&gt;</code>&lt;/div&gt;</p>\n<p><a href=\"https://example.test\">https://example.test</a></p>\n"
        );
    }
    #[test]
    fn bare_email_and_angle_email_have_distinct_semantics() {
        assert_eq!(
            render("x@example.test <x@example.test>"),
            "<p>x@example.test <a href=\"mailto:x@example.test\">x@example.test</a></p>\n"
        );
    }
}

#[cfg(test)]
mod adaptation_tests {
    use super::render;
    #[test]
    fn source_positions_follow_unicode_and_tabs() {
        assert_eq!(
            render("é😀\t<script>x</script> <https://example.test>"),
            "<p>é😀\t&lt;script&gt;x&lt;/script&gt; <a href=\"https://example.test\">https://example.test</a></p>\n"
        );
        assert_eq!(
            render("[x](<  /path  >)"),
            "<p><a href=\"%20%20/path%20%20\">x</a></p>\n"
        );
    }
    #[test]
    fn many_raw_html_blocks_complete_with_all_content() {
        let source = "<div>\n".repeat(16_000);
        let start = std::time::Instant::now();
        let html = render(&source);
        eprintln!("96KB raw HTML rendering: {:?}", start.elapsed());
        assert_eq!(html.matches("&lt;div&gt;").count(), 16_000);
        assert!(start.elapsed() < std::time::Duration::from_secs(5));
    }
}
