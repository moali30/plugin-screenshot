// Turns text copied from Claude (Markdown with Arabic) into something that displays
// right-to-left properly:
//   - HTML with the right direction on every block (for the viewer, Word, Docs, e-mail)
//   - plain text without ** and ## and with a right-to-left mark on Arabic lines
//     (for WhatsApp, Telegram, Messenger...)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenshotKeeper
{
    enum MdKind { Heading, Paragraph, List, Code, Table, Quote, Rule }

    sealed class MdListItem
    {
        public int Indent;
        public int Depth;
        public bool Ordered;
        public string Number = "";
        public readonly List<string> Lines = new List<string>();
    }

    sealed class MdBlock
    {
        public MdKind Kind;
        public int Level;
        public readonly List<string> Lines = new List<string>();
        public readonly List<MdListItem> Items = new List<MdListItem>();
        public readonly List<List<string>> Rows = new List<List<string>>();
        public List<MdBlock> Children = new List<MdBlock>();

        /// <summary>All the text of the block, used to decide its direction.</summary>
        public string AllText()
        {
            StringBuilder sb = new StringBuilder();
            foreach (string l in Lines) sb.Append(l).Append('\n');
            foreach (MdListItem it in Items) foreach (string l in it.Lines) sb.Append(l).Append('\n');
            foreach (List<string> r in Rows) foreach (string c in r) sb.Append(c).Append('\n');
            foreach (MdBlock b in Children) sb.Append(b.AllText());
            return sb.ToString();
        }
    }

    static class ArabicFormatter
    {
        const string FontStack = "'Segoe UI', Tahoma, Arial, sans-serif";
        const string MonoStack = "Consolas, 'Courier New', monospace";

        static readonly Regex HeadingRx = new Regex(@"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$");
        static readonly Regex RuleRx = new Regex(@"^\s{0,3}([-*_])(\s*\1){2,}\s*$");
        static readonly Regex ListRx = new Regex(@"^(\s*)(?:[-*+•]|(\d{1,3})[.)])\s+(.*)$");
        static readonly Regex FenceRx = new Regex(@"^\s{0,3}(```+|~~~+)\s*(.*)$");
        static readonly Regex TableSepRx = new Regex(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$");
        static readonly Regex QuoteRx = new Regex(@"^\s{0,3}>\s?(.*)$");

        static readonly Regex CodeSpanRx = new Regex(@"(`+)(.+?)\1");
        static readonly Regex LinkRx = new Regex(@"\[([^\]]+)\]\(((?:[^()\s]|\([^()\s]*\))+)\)");
        static readonly Regex BoldItalicRx = new Regex(@"\*\*\*(?=\S)(.+?)(?<=\S)\*\*\*");
        static readonly Regex BoldRx = new Regex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*");
        static readonly Regex BoldUnderRx = new Regex(@"(?<![\w_])__(?=\S)(.+?)(?<=\S)__(?![\w_])");
        static readonly Regex ItalicRx = new Regex(@"(?<![*\w])\*(?=[^\s*])([^*]+?)(?<=[^\s*])\*(?![*\w])");
        static readonly Regex ItalicUnderRx = new Regex(@"(?<![\w_])_(?=[^\s_])([^_]+?)(?<=[^\s_])_(?![\w_])");
        static readonly Regex StrikeRx = new Regex(@"~~(?=\S)(.+?)(?<=\S)~~");

        // ------------------------------------------------------------------
        // Parsing
        // ------------------------------------------------------------------

        public static List<MdBlock> Parse(string text)
        {
            string[] lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            return ParseLines(lines);
        }

        static List<MdBlock> ParseLines(IList<string> lines)
        {
            List<MdBlock> blocks = new List<MdBlock>();
            MdBlock para = null, list = null;
            int i = 0;
            while (i < lines.Count)
            {
                string line = lines[i];
                Match m;

                // ``` code ```
                m = FenceRx.Match(line);
                if (m.Success)
                {
                    para = null;
                    list = null;
                    string fence = m.Groups[1].Value;
                    MdBlock code = new MdBlock();
                    code.Kind = MdKind.Code;
                    i++;
                    while (i < lines.Count && !lines[i].TrimStart().StartsWith(fence))
                    {
                        code.Lines.Add(lines[i]);
                        i++;
                    }
                    i++;   // closing fence
                    blocks.Add(code);
                    continue;
                }

                // blank line: ends a paragraph; a list continues if the next line is another item
                if (line.Trim().Length == 0)
                {
                    para = null;
                    if (list != null && !(i + 1 < lines.Count && ListRx.IsMatch(lines[i + 1])))
                        list = null;
                    i++;
                    continue;
                }

                m = HeadingRx.Match(line);
                if (m.Success)
                {
                    para = null;
                    list = null;
                    MdBlock h = new MdBlock();
                    h.Kind = MdKind.Heading;
                    h.Level = m.Groups[1].Length;
                    h.Lines.Add(m.Groups[2].Value);
                    blocks.Add(h);
                    i++;
                    continue;
                }

                if (RuleRx.IsMatch(line))
                {
                    para = null;
                    list = null;
                    MdBlock r = new MdBlock();
                    r.Kind = MdKind.Rule;
                    blocks.Add(r);
                    i++;
                    continue;
                }

                // | table | rows |
                if (line.Contains("|") && i + 1 < lines.Count && lines[i + 1].Contains("|") &&
                    TableSepRx.IsMatch(lines[i + 1]))
                {
                    para = null;
                    list = null;
                    MdBlock t = new MdBlock();
                    t.Kind = MdKind.Table;
                    t.Rows.Add(SplitRow(line));
                    i += 2;
                    while (i < lines.Count && lines[i].Contains("|") && lines[i].Trim().Length > 0)
                    {
                        t.Rows.Add(SplitRow(lines[i]));
                        i++;
                    }
                    blocks.Add(t);
                    continue;
                }

                // > quote
                m = QuoteRx.Match(line);
                if (m.Success)
                {
                    para = null;
                    list = null;
                    List<string> inner = new List<string>();
                    while (i < lines.Count)
                    {
                        Match qm = QuoteRx.Match(lines[i]);
                        if (!qm.Success) break;
                        inner.Add(qm.Groups[1].Value);
                        i++;
                    }
                    MdBlock q = new MdBlock();
                    q.Kind = MdKind.Quote;
                    q.Children = ParseLines(inner);
                    blocks.Add(q);
                    continue;
                }

                // - list item / 1. list item
                m = ListRx.Match(line);
                if (m.Success)
                {
                    para = null;
                    if (list == null)
                    {
                        list = new MdBlock();
                        list.Kind = MdKind.List;
                        blocks.Add(list);
                    }
                    MdListItem item = new MdListItem();
                    item.Indent = IndentWidth(m.Groups[1].Value);
                    item.Ordered = m.Groups[2].Success;
                    item.Number = item.Ordered ? m.Groups[2].Value : "";
                    item.Lines.Add(m.Groups[3].Value);
                    list.Items.Add(item);
                    i++;
                    continue;
                }

                // indented line right after a list item belongs to that item
                if (list != null && list.Items.Count > 0 && (line.StartsWith(" ") || line.StartsWith("\t")))
                {
                    list.Items[list.Items.Count - 1].Lines.Add(line.Trim());
                    i++;
                    continue;
                }

                list = null;
                if (para == null)
                {
                    para = new MdBlock();
                    para.Kind = MdKind.Paragraph;
                    blocks.Add(para);
                }
                para.Lines.Add(line.Trim());
                i++;
            }

            foreach (MdBlock b in blocks)
                if (b.Kind == MdKind.List) AssignDepths(b.Items);
            return blocks;
        }

        static int IndentWidth(string ws)
        {
            int n = 0;
            foreach (char c in ws) n += c == '\t' ? 4 : 1;
            return n;
        }

        static void AssignDepths(List<MdListItem> items)
        {
            List<int> stack = new List<int>();
            foreach (MdListItem it in items)
            {
                while (stack.Count > 0 && it.Indent < stack[stack.Count - 1]) stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0 || it.Indent > stack[stack.Count - 1]) stack.Add(it.Indent);
                it.Depth = stack.Count - 1;
            }
        }

        static List<string> SplitRow(string line)
        {
            string s = line.Trim();
            if (s.StartsWith("|")) s = s.Substring(1);
            if (s.EndsWith("|") && !s.EndsWith("\\|")) s = s.Substring(0, s.Length - 1);
            s = s.Replace("\\|", "\u0001");
            return s.Split('|').Select(c => c.Replace("\u0001", "|").Trim()).ToList();
        }

        // ------------------------------------------------------------------
        // HTML
        // ------------------------------------------------------------------

        /// <summary>The formatted text as an HTML fragment with inline styles (works in Word, Docs and e-mail).</summary>
        public static string ToHtmlFragment(string text)
        {
            List<MdBlock> blocks = Parse(text);
            StringBuilder sb = new StringBuilder();
            RenderBlocks(blocks, sb);
            return sb.ToString();
        }

        /// <summary>A complete page for the viewer window.</summary>
        public static string ToViewerPage(string text, int zoomPercent)
        {
            bool rtl = TextUtil.HasArabic(text);
            return "<!DOCTYPE html><html dir=\"" + (rtl ? "rtl" : "ltr") + "\"><head>" +
                   "<meta charset=\"utf-8\"><meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\">" +
                   "<style>html,body{margin:0;background:#fff}" +
                   "body{font-family:" + FontStack + ";font-size:17px;line-height:1.8;color:#1f2328;" +
                   "padding:20px 28px 40px 28px;zoom:" + zoomPercent + "%;word-wrap:break-word}" +
                   "a{color:#0969da}::selection{background:#cfe3ff}</style></head><body>" +
                   ToHtmlFragment(text) + "</body></html>";
        }

        /// <summary>A friendly page shown when there is nothing to display.</summary>
        public static string MessagePage(string title, string body, int zoomPercent)
        {
            return "<!DOCTYPE html><html dir=\"rtl\"><head><meta charset=\"utf-8\">" +
                   "<meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\"><style>" +
                   "body{font-family:" + FontStack + ";font-size:17px;line-height:1.9;color:#57606a;" +
                   "text-align:center;padding:60px 30px;zoom:" + zoomPercent + "%}" +
                   "h2{color:#1f2328;font-size:1.3em;margin:0 0 .6em}</style></head><body>" +
                   "<h2>" + Html(title) + "</h2><p>" + Html(body).Replace("\n", "<br>") + "</p></body></html>";
        }

        static void RenderBlocks(List<MdBlock> blocks, StringBuilder sb)
        {
            foreach (MdBlock b in blocks)
            {
                bool rtl = TextUtil.IsMostlyArabic(b.AllText());
                string dir = rtl ? "rtl" : "ltr";
                string align = rtl ? "right" : "left";
                string dirStyle = "direction:" + dir + ";text-align:" + align + ";";

                switch (b.Kind)
                {
                    case MdKind.Heading:
                    {
                        double[] sizes = { 1.55, 1.35, 1.2, 1.08, 1.0, 1.0 };
                        int lvl = Math.Max(1, Math.Min(6, b.Level));
                        sb.Append("<h").Append(lvl).Append(" dir=\"").Append(dir).Append("\" style=\"").Append(dirStyle)
                          .Append("margin:1.1em 0 .45em 0;font-weight:bold;line-height:1.4;font-size:")
                          .Append(sizes[lvl - 1].ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("em\">")
                          .Append(Inline(b.Lines[0])).Append("</h").Append(lvl).Append(">");
                        break;
                    }
                    case MdKind.Paragraph:
                        sb.Append("<p dir=\"").Append(dir).Append("\" style=\"").Append(dirStyle).Append("margin:0 0 .85em 0\">")
                          .Append(string.Join("<br>", b.Lines.Select(Inline))).Append("</p>");
                        break;
                    case MdKind.List:
                        RenderList(b.Items, dir, align, sb);
                        break;
                    case MdKind.Code:
                        sb.Append("<pre dir=\"ltr\" style=\"direction:ltr;text-align:left;font-family:").Append(MonoStack)
                          .Append(";font-size:.88em;line-height:1.5;background:#f6f8fa;border:1px solid #d8dee4;")
                          .Append("border-radius:6px;padding:10px 14px;margin:0 0 .85em 0;white-space:pre-wrap;word-wrap:break-word\">")
                          .Append(Html(string.Join("\n", b.Lines))).Append("</pre>");
                        break;
                    case MdKind.Table:
                        RenderTable(b, dir, align, sb);
                        break;
                    case MdKind.Quote:
                        sb.Append("<blockquote dir=\"").Append(dir).Append("\" style=\"").Append(dirStyle)
                          .Append("margin:0 0 .85em 0;padding:.1em 1em;color:#57606a;border-")
                          .Append(rtl ? "right" : "left").Append(":4px solid #d0d7de\">");
                        RenderBlocks(b.Children, sb);
                        sb.Append("</blockquote>");
                        break;
                    case MdKind.Rule:
                        sb.Append("<hr style=\"border:0;border-top:1px solid #d0d7de;margin:1.2em 0\">");
                        break;
                }
            }
        }

        static void RenderList(List<MdListItem> items, string dir, string align, StringBuilder sb)
        {
            List<bool> open = new List<bool>();   // one entry per open level: is it numbered?
            string pad = dir == "rtl" ? "padding-right" : "padding-left";
            foreach (MdListItem it in items)
            {
                int d = Math.Min(it.Depth, open.Count);
                while (open.Count > d + 1)
                {
                    sb.Append("</li>").Append(open[open.Count - 1] ? "</ol>" : "</ul>");
                    open.RemoveAt(open.Count - 1);
                }
                if (open.Count == d + 1)
                {
                    if (open[d] != it.Ordered)
                    {
                        sb.Append("</li>").Append(open[d] ? "</ol>" : "</ul>");
                        open.RemoveAt(d);
                    }
                    else
                    {
                        sb.Append("</li>");
                    }
                }
                if (open.Count < d + 1)
                {
                    string tag = it.Ordered ? "ol" : "ul";
                    sb.Append('<').Append(tag).Append(" dir=\"").Append(dir).Append('"');
                    int start;
                    if (it.Ordered && int.TryParse(it.Number, out start) && start != 1)
                        sb.Append(" start=\"").Append(start).Append('"');
                    sb.Append(" style=\"direction:").Append(dir).Append(";text-align:").Append(align)
                      .Append(";margin:0 0 ").Append(d == 0 ? ".85em" : "0").Append(" 0;")
                      .Append(pad).Append(":1.7em\">");
                    open.Add(it.Ordered);
                }
                sb.Append("<li style=\"margin:.2em 0\">").Append(string.Join("<br>", it.Lines.Select(Inline)));
            }
            while (open.Count > 0)
            {
                sb.Append("</li>").Append(open[open.Count - 1] ? "</ol>" : "</ul>");
                open.RemoveAt(open.Count - 1);
            }
        }

        static void RenderTable(MdBlock b, string dir, string align, StringBuilder sb)
        {
            int cols = b.Rows.Max(r => r.Count);
            sb.Append("<table dir=\"").Append(dir).Append("\" style=\"direction:").Append(dir)
              .Append(";border-collapse:collapse;margin:0 0 .85em 0\">");
            for (int r = 0; r < b.Rows.Count; r++)
            {
                bool head = r == 0;
                sb.Append("<tr>");
                for (int c = 0; c < cols; c++)
                {
                    string cell = c < b.Rows[r].Count ? b.Rows[r][c] : "";
                    string tag = head ? "th" : "td";
                    sb.Append('<').Append(tag).Append(" style=\"border:1px solid #d0d7de;padding:6px 12px;vertical-align:top;text-align:")
                      .Append(align).Append(head ? ";background:#f6f8fa;font-weight:bold" : "").Append("\">")
                      .Append(Inline(cell)).Append("</").Append(tag).Append('>');
                }
                sb.Append("</tr>");
            }
            sb.Append("</table>");
        }

        /// <summary>Inline Markdown (bold, italic, code, links) to HTML. Everything else is escaped.</summary>
        static string Inline(string s)
        {
            StringBuilder sb = new StringBuilder();
            int pos = 0;
            foreach (Match m in CodeSpanRx.Matches(s))
            {
                sb.Append(InlineFormat(Html(s.Substring(pos, m.Index - pos))));
                sb.Append("<code dir=\"ltr\" style=\"font-family:").Append(MonoStack)
                  .Append(";font-size:.9em;background:#eff1f3;border-radius:4px;padding:1px 5px\">")
                  .Append(Html(m.Groups[2].Value.Trim())).Append("</code>");
                pos = m.Index + m.Length;
            }
            sb.Append(InlineFormat(Html(s.Substring(pos))));
            return sb.ToString();
        }

        static string InlineFormat(string escaped)
        {
            string s = LinkRx.Replace(escaped, delegate(Match m)
            {
                string url = m.Groups[2].Value;
                bool safe = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
                return safe ? "<a href=\"" + url + "\">" + m.Groups[1].Value + "</a>" : m.Groups[1].Value;
            });
            s = BoldItalicRx.Replace(s, "<b><i>$1</i></b>");
            s = BoldRx.Replace(s, "<b>$1</b>");
            s = BoldUnderRx.Replace(s, "<b>$1</b>");
            s = ItalicRx.Replace(s, "<i>$1</i>");
            s = ItalicUnderRx.Replace(s, "<i>$1</i>");
            s = StrikeRx.Replace(s, "<s>$1</s>");
            return s;
        }

        public static string Html(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------
        // Plain text (WhatsApp, Telegram, Messenger, notes...)
        // ------------------------------------------------------------------

        /// <summary>
        /// The text without Markdown symbols. Every line that has Arabic starts with an invisible
        /// right-to-left mark, so chat apps show it right-to-left even when it starts with a number
        /// or an English word.
        /// </summary>
        public static string ToPlainText(string text)
        {
            List<string> outLines = new List<string>();
            RenderPlain(Parse(text), outLines, "");
            while (outLines.Count > 0 && outLines[outLines.Count - 1].Length == 0) outLines.RemoveAt(outLines.Count - 1);
            return string.Join("\r\n", outLines.Select(MarkLine));
        }

        static void RenderPlain(List<MdBlock> blocks, List<string> o, string prefix)
        {
            for (int bi = 0; bi < blocks.Count; bi++)
            {
                MdBlock b = blocks[bi];
                switch (b.Kind)
                {
                    case MdKind.Heading:
                        o.Add(prefix + InlinePlain(b.Lines[0]));
                        break;
                    case MdKind.Paragraph:
                        foreach (string l in b.Lines) o.Add(prefix + InlinePlain(l));
                        break;
                    case MdKind.List:
                        foreach (MdListItem it in b.Items)
                        {
                            string indent = new string(' ', it.Depth * 4);
                            string bullet = it.Ordered ? it.Number + ". " : (it.Depth == 0 ? "• " : "◦ ");
                            for (int k = 0; k < it.Lines.Count; k++)
                                o.Add(prefix + indent + (k == 0 ? bullet : new string(' ', bullet.Length)) + InlinePlain(it.Lines[k]));
                        }
                        break;
                    case MdKind.Code:
                        foreach (string l in b.Lines) o.Add("\u0002" + prefix + l);   // \u0002 = keep as is
                        break;
                    case MdKind.Table:
                        foreach (List<string> r in b.Rows)
                            o.Add(prefix + string.Join("  |  ", r.Select(InlinePlain)));
                        break;
                    case MdKind.Quote:
                        RenderPlain(b.Children, o, prefix + "> ");
                        break;
                    case MdKind.Rule:
                        o.Add(prefix + "──────────");
                        break;
                }
                if (bi < blocks.Count - 1) o.Add("");
            }
        }

        static string MarkLine(string line)
        {
            if (line.Length > 0 && line[0] == '\u0002') return line.Substring(1);
            return TextUtil.IsMostlyArabic(line) ? TextUtil.RLM + line : line;
        }

        static string InlinePlain(string s)
        {
            StringBuilder sb = new StringBuilder();
            int pos = 0;
            foreach (Match m in CodeSpanRx.Matches(s))
            {
                sb.Append(StripMarks(s.Substring(pos, m.Index - pos)));
                sb.Append(m.Groups[2].Value.Trim());
                pos = m.Index + m.Length;
            }
            sb.Append(StripMarks(s.Substring(pos)));
            return sb.ToString();
        }

        static string StripMarks(string s)
        {
            s = LinkRx.Replace(s, delegate(Match m)
            {
                return m.Groups[1].Value == m.Groups[2].Value ? m.Groups[1].Value : m.Groups[1].Value + " (" + m.Groups[2].Value + ")";
            });
            s = BoldItalicRx.Replace(s, "$1");
            s = BoldRx.Replace(s, "$1");
            s = BoldUnderRx.Replace(s, "$1");
            s = ItalicRx.Replace(s, "$1");
            s = ItalicUnderRx.Replace(s, "$1");
            s = StrikeRx.Replace(s, "$1");
            return s;
        }

        // ------------------------------------------------------------------
        // Clipboard
        // ------------------------------------------------------------------

        /// <summary>The "HTML Format" clipboard data that Word, Google Docs and e-mail apps read.</summary>
        public static MemoryStream ToClipboardHtml(string text)
        {
            bool rtl = TextUtil.HasArabic(text);
            string fragment = "<div dir=\"" + (rtl ? "rtl" : "ltr") + "\" style=\"direction:" + (rtl ? "rtl" : "ltr") +
                              ";text-align:" + (rtl ? "right" : "left") + ";font-family:" + FontStack +
                              ";font-size:12pt;line-height:1.6\">" + ToHtmlFragment(text) + "</div>";
            const string headerFormat =
                "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
            string pre = "<html><head><meta charset=\"utf-8\"></head><body>\r\n<!--StartFragment-->";
            string post = "<!--EndFragment-->\r\n</body></html>";

            Encoding utf8 = new UTF8Encoding(false);
            int headerLen = string.Format(headerFormat, 0, 0, 0, 0).Length;
            int startHtml = headerLen;
            int startFragment = startHtml + utf8.GetByteCount(pre);
            int endFragment = startFragment + utf8.GetByteCount(fragment);
            int endHtml = endFragment + utf8.GetByteCount(post);

            string all = string.Format(headerFormat, startHtml, endHtml, startFragment, endFragment) + pre + fragment + post;
            return new MemoryStream(utf8.GetBytes(all));
        }
    }
}
