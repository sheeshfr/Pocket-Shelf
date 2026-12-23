using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PocketShelf.Services;

public sealed record DocChapterInput(
    string Id,
    string Title,
    string Html,
    string BaseDir
);

public sealed record ParsedDocumentInput(
    string Title,
    string Author,
    string Language,
    string Uid,
    byte[]? CoverBytes,
    List<DocChapterInput> Chapters
);

public static class DocumentImportService
{
    private static readonly MarkdownPipeline MdPipeline = new MarkdownPipelineBuilder()
        .UseEmphasisExtras()
        .UsePipeTables()
        .UseGridTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseGenericAttributes()
        .Build();

    private static readonly char[] Win1252High =
    {
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    };

    public static bool IsSupportedInputPath(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".epub" or ".md" or ".markdown" or ".txt" or ".rtf";
    }

    public static bool IsDocumentFormat(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".md" or ".markdown" or ".txt" or ".rtf";
    }

    public static ParsedDocumentInput ParseDocument(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".md" or ".markdown" => ParseMarkdownFile(path),
            ".txt" => ParseTxtFile(path),
            ".rtf" => ParseRtfFile(path),
            _ => throw new NotSupportedException($"Unsupported document extension '{ext}'")
        };
    }

    // --- 1. Pretty Markdown (.md / .markdown) Parser ---

    public static ParsedDocumentInput ParseMarkdownFile(string path)
    {
        string raw = ReadTextUtf8OrWin1252(File.ReadAllBytes(path));
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);

        string title = "";
        string author = "";
        string lang = "en";
        string coverRel = "";

        // Strip YAML frontmatter (--- ... ---) cleanly so raw YAML never leaks into the book
        Match yamlM = Regex.Match(raw, @"\A(?:\uFEFF)?---\r?\n(.*?)\r?\n---(?:\r?\n|$)", RegexOptions.Singleline);
        if (yamlM.Success)
        {
            foreach (string line in yamlM.Groups[1].Value.Split('\n'))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string k = line[..colon].Trim().ToLowerInvariant();
                string v = line[(colon + 1)..].Trim().Trim('"', '\'');
                if (string.IsNullOrWhiteSpace(v)) continue;
                switch (k)
                {
                    case "title": title = v; break;
                    case "author" or "creator": author = v; break;
                    case "lang" or "language": lang = v; break;
                    case "cover" or "image": coverRel = v; break;
                }
            }
            raw = raw[yamlM.Length..];
        }

        // Remove HTML comments & normalize Obsidian wiki-images ![[file.png|alt]] -> ![alt](file.png)
        raw = Regex.Replace(raw, @"<!--.*?-->", "", RegexOptions.Singleline);
        raw = Regex.Replace(raw, @"!\[\[([^\]|]+?)(?:\|([^\]]*))?\]\]", m =>
        {
            string target = m.Groups[1].Value.Trim();
            string alt = m.Groups[2].Success ? m.Groups[2].Value.Trim() : Path.GetFileNameWithoutExtension(target);
            return $"![{alt}]({target})";
        });

        MarkdownDocument mdDoc = Markdown.Parse(raw, MdPipeline);

        // Determine chapter split level: H1 if >= 2 H1s, else H2 if >= 2 H2s, else single chapter
        var headings = mdDoc.Descendants<HeadingBlock>().ToList();
        int h1Count = headings.Count(h => h.Level == 1);
        int h2Count = headings.Count(h => h.Level == 2);
        int splitLevel = h1Count >= 2 ? 1 : (h1Count <= 1 && h2Count >= 2 ? 2 : 0);

        if (string.IsNullOrWhiteSpace(title))
        {
            HeadingBlock? firstH1 = headings.FirstOrDefault(h => h.Level == 1);
            if (firstH1 is not null) title = ExtractInlinePlainText(firstH1.Inline).Trim();
        }
        if (string.IsNullOrWhiteSpace(title)) title = stem;
        if (string.IsNullOrWhiteSpace(author)) author = "Unknown";

        byte[]? coverBytes = null;
        if (!string.IsNullOrWhiteSpace(coverRel))
        {
            string covPath = Path.GetFullPath(Path.Combine(baseDir, coverRel));
            if (File.Exists(covPath)) coverBytes = File.ReadAllBytes(covPath);
        }

        var chapters = new List<DocChapterInput>();
        var curBody = new StringBuilder();
        string curTitle = title;
        int chapIdx = 0;

        void FlushChapter()
        {
            string inner = curBody.ToString().Trim();
            if (string.IsNullOrWhiteSpace(inner)) return;
            chapIdx++;
            chapters.Add(new DocChapterInput(
                $"md_ch_{chapIdx:D3}",
                string.IsNullOrWhiteSpace(curTitle) ? $"Section {chapIdx}" : curTitle,
                WrapXhtml(curTitle, lang, inner),
                baseDir
            ));
            curBody.Clear();
        }

        foreach (Block block in mdDoc)
        {
            if (block is HeadingBlock hb && splitLevel > 0 && hb.Level == splitLevel && curBody.Length > 0)
            {
                FlushChapter();
                curTitle = ExtractInlinePlainText(hb.Inline).Trim();
            }
            else if (block is HeadingBlock hbFirst && curBody.Length == 0 && hbFirst.Level <= 2)
            {
                string ht = ExtractInlinePlainText(hbFirst.Inline).Trim();
                if (!string.IsNullOrWhiteSpace(ht)) curTitle = ht;
            }

            RenderMdBlock(block, curBody);
        }
        FlushChapter();

        if (chapters.Count == 0)
        {
            chapters.Add(new DocChapterInput("md_ch_001", title, WrapXhtml(title, lang, $"<p>{WebUtility.HtmlEncode(title)}</p>"), baseDir));
        }

        string uid = DeterministicUuid($"md|{title}|{author}|{stem}");
        return new ParsedDocumentInput(title, author, lang, uid, coverBytes, chapters);
    }

    private static void RenderMdBlock(Block block, StringBuilder sb)
    {
        switch (block)
        {
            case HeadingBlock hb:
            {
                int lvl = Math.Clamp(hb.Level, 1, 6);
                sb.Append($"<h{lvl}>");
                RenderMdInlines(hb.Inline, sb);
                sb.AppendLine($"</h{lvl}>");
                break;
            }
            case ParagraphBlock pb:
            {
                string inner = RenderMdInlinesToString(pb.Inline).Trim();
                if (!string.IsNullOrEmpty(inner))
                    sb.AppendLine($"<p>{inner}</p>");
                break;
            }
            case QuoteBlock qb:
            {
                sb.AppendLine("<blockquote>");
                bool firstPara = true;
                foreach (Block child in qb)
                {
                    if (firstPara && child is ParagraphBlock qpb)
                    {
                        firstPara = false;
                        string inner = RenderMdInlinesToString(qpb.Inline).Trim();
                        Match callout = Regex.Match(inner, @"^\[!(NOTE|TIP|WARNING|IMPORTANT|CAUTION)\]\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                        if (callout.Success)
                        {
                            string kind = callout.Groups[1].Value.ToUpperInvariant();
                            string rest = callout.Groups[2].Value.Trim();
                            sb.AppendLine(string.IsNullOrEmpty(rest)
                                ? $"<p><strong>{kind}:</strong></p>"
                                : $"<p><strong>{kind}:</strong> {rest}</p>");
                        }
                        else if (!string.IsNullOrEmpty(inner))
                        {
                            sb.AppendLine($"<p>{inner}</p>");
                        }
                    }
                    else
                    {
                        RenderMdBlock(child, sb);
                    }
                }
                sb.AppendLine("</blockquote>");
                break;
            }
            case CodeBlock cb:
            {
                var lines = new List<string>();
                for (int i = 0; i < cb.Lines.Count; i++)
                {
                    lines.Add(WebUtility.HtmlEncode(cb.Lines.Lines[i].Slice.ToString()));
                }
                while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
                if (lines.Count > 0)
                    sb.AppendLine($"<pre>{string.Join("<br/>", lines)}</pre>");
                break;
            }
            case ThematicBreakBlock:
            {
                sb.AppendLine("<hr/>");
                break;
            }
            case ListBlock lb:
            {
                string listTag = lb.IsOrdered ? "ol" : "ul";
                sb.AppendLine($"<{listTag}>");
                foreach (Block item in lb)
                {
                    if (item is ListItemBlock lib)
                    {
                        sb.Append("<li>");
                        bool first = true;
                        foreach (Block sub in lib)
                        {
                            if (first && sub is ParagraphBlock spb)
                            {
                                first = false;
                                sb.Append(RenderMdInlinesToString(spb.Inline).Trim());
                            }
                            else if (sub is ParagraphBlock spb2)
                            {
                                sb.Append("<br/>");
                                sb.Append(RenderMdInlinesToString(spb2.Inline).Trim());
                            }
                            else
                            {
                                sb.AppendLine();
                                RenderMdBlock(sub, sb);
                            }
                        }
                        sb.AppendLine("</li>");
                    }
                }
                sb.AppendLine($"</{listTag}>");
                break;
            }
            case Table table:
            {
                var headers = new List<string>();
                foreach (Block r in table)
                {
                    if (r is TableRow tr && tr.IsHeader)
                    {
                        foreach (Block c in tr)
                        {
                            if (c is TableCell tc)
                                headers.Add(ExtractTableCellPlain(tc));
                        }
                        break;
                    }
                }

                foreach (Block r in table)
                {
                    if (r is not TableRow tr || tr.IsHeader) continue;
                    var parts = new List<string>();
                    int col = 0;
                    foreach (Block c in tr)
                    {
                        if (c is not TableCell tc) continue;
                        string cellHtml = RenderTableCellHtml(tc);
                        if (!string.IsNullOrWhiteSpace(cellHtml))
                        {
                            string hdr = col < headers.Count && !string.IsNullOrWhiteSpace(headers[col])
                                ? headers[col]
                                : $"Col {col + 1}";
                            parts.Add($"<strong>{WebUtility.HtmlEncode(hdr)}:</strong> {cellHtml}");
                        }
                        col++;
                    }
                    if (parts.Count > 0)
                        sb.AppendLine($"<p>{string.Join(" · ", parts)}</p>");
                }
                break;
            }
            case ContainerBlock cb:
            {
                foreach (Block child in cb)
                    RenderMdBlock(child, sb);
                break;
            }
        }
    }

    private static string ExtractTableCellPlain(TableCell tc)
    {
        var sb = new StringBuilder();
        foreach (Block b in tc)
        {
            if (b is ParagraphBlock pb) sb.Append(ExtractInlinePlainText(pb.Inline));
        }
        return sb.ToString().Trim();
    }

    private static string RenderTableCellHtml(TableCell tc)
    {
        var parts = new List<string>();
        foreach (Block b in tc)
        {
            if (b is ParagraphBlock pb)
            {
                string s = RenderMdInlinesToString(pb.Inline).Trim();
                if (!string.IsNullOrEmpty(s)) parts.Add(s);
            }
        }
        return string.Join(" ", parts);
    }

    private static string RenderMdInlinesToString(ContainerInline? container)
    {
        if (container is null) return "";
        var sb = new StringBuilder();
        RenderMdInlines(container, sb);
        return sb.ToString();
    }

    private static void RenderMdInlines(ContainerInline? container, StringBuilder sb)
    {
        if (container is null) return;
        foreach (Inline inl in container)
        {
            switch (inl)
            {
                case LiteralInline lit:
                    sb.Append(WebUtility.HtmlEncode(lit.Content.ToString()));
                    break;
                case LineBreakInline lb:
                    sb.Append(lb.IsHard ? "<br/>" : " ");
                    break;
                case CodeInline ci:
                    sb.Append($"<code>{WebUtility.HtmlEncode(ci.Content)}</code>");
                    break;
                case TaskList tl:
                    sb.Append(tl.Checked ? "☑ " : "☐ ");
                    break;
                case EmphasisInline ei:
                {
                    string tag = ei.DelimiterChar == '~'
                        ? "small"
                        : (ei.DelimiterCount >= 2 ? "strong" : "em");
                    sb.Append($"<{tag}>");
                    RenderMdInlines(ei, sb);
                    sb.Append($"</{tag}>");
                    break;
                }
                case LinkInline li:
                {
                    if (li.IsImage)
                    {
                        string src = (li.Url ?? "").Trim();
                        string alt = ExtractInlinePlainText(li).Trim();
                        if (string.IsNullOrEmpty(alt)) alt = li.Title ?? "image";
                        if (!string.IsNullOrEmpty(src) && !src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            sb.Append($"<img src=\"{WebUtility.HtmlEncode(src)}\" alt=\"{WebUtility.HtmlEncode(alt)}\"/>");
                        }
                        else if (!string.IsNullOrEmpty(alt))
                        {
                            sb.Append($"<em>[Image: {WebUtility.HtmlEncode(alt)}]</em>");
                        }
                    }
                    else
                    {
                        string label = RenderMdInlinesToString(li);
                        if (string.IsNullOrWhiteSpace(label))
                            label = WebUtility.HtmlEncode(li.Url ?? "");
                        sb.Append(label);
                    }
                    break;
                }
                case AutolinkInline ai:
                    sb.Append(WebUtility.HtmlEncode(ai.Url));
                    break;
                case HtmlEntityInline hei:
                    sb.Append(WebUtility.HtmlEncode(hei.Transcoded.ToString()));
                    break;
                case HtmlInline hi:
                {
                    string tag = hi.Tag.Trim();
                    if (Regex.IsMatch(tag, @"^<(?:strong|b|em|i|small|sub|sup|u|br\s*/?|/(?:strong|b|em|i|small|sub|sup|u))>$", RegexOptions.IgnoreCase))
                        sb.Append(tag);
                    break;
                }
                case ContainerInline ci2:
                    RenderMdInlines(ci2, sb);
                    break;
            }
        }
    }

    private static string ExtractInlinePlainText(ContainerInline? container)
    {
        if (container is null) return "";
        var sb = new StringBuilder();
        foreach (Inline inl in container)
        {
            switch (inl)
            {
                case LiteralInline lit: sb.Append(lit.Content.ToString()); break;
                case LineBreakInline: sb.Append(' '); break;
                case CodeInline ci: sb.Append(ci.Content); break;
                case HtmlEntityInline hei: sb.Append(hei.Transcoded.ToString()); break;
                case ContainerInline ci2: sb.Append(ExtractInlinePlainText(ci2)); break;
            }
        }
        return sb.ToString();
    }

    // --- 2. Plain Text (.txt) Parser ---

    public static ParsedDocumentInput ParseTxtFile(string path)
    {
        string text = ReadTextUtf8OrWin1252(File.ReadAllBytes(path));
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);

        string title = "";
        string author = "";
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        foreach (string line in lines.Take(40))
        {
            Match tm = Regex.Match(line, @"^Title:\s*(.+)$", RegexOptions.IgnoreCase);
            if (tm.Success && string.IsNullOrWhiteSpace(title)) title = tm.Groups[1].Value.Trim();
            Match am = Regex.Match(line, @"^Author:\s*(.+)$", RegexOptions.IgnoreCase);
            if (am.Success && string.IsNullOrWhiteSpace(author)) author = am.Groups[1].Value.Trim();
        }

        if (string.IsNullOrWhiteSpace(title) && stem.Contains(" - ", StringComparison.Ordinal))
        {
            string[] parts = stem.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (string.IsNullOrWhiteSpace(author) && parts.Length == 2)
            {
                author = parts[0];
                title = parts[1];
            }
        }
        if (string.IsNullOrWhiteSpace(title)) title = stem;
        if (string.IsNullOrWhiteSpace(author)) author = "Unknown";

        var chapters = new List<DocChapterInput>();
        var curHtml = new StringBuilder();
        var paraBuf = new StringBuilder();
        string curChapTitle = title;
        int chapNum = 0;

        void FlushPara()
        {
            string p = paraBuf.ToString().Trim();
            paraBuf.Clear();
            if (string.IsNullOrWhiteSpace(p)) return;
            curHtml.AppendLine($"<p>{WebUtility.HtmlEncode(p)}</p>");
        }

        void FlushChap()
        {
            FlushPara();
            string inner = curHtml.ToString().Trim();
            if (string.IsNullOrEmpty(inner)) return;
            chapNum++;
            chapters.Add(new DocChapterInput($"txt_ch_{chapNum:D3}", curChapTitle, WrapXhtml(curChapTitle, "en", inner), baseDir));
            curHtml.Clear();
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                FlushPara();
                continue;
            }

            bool prevBlank = i == 0 || string.IsNullOrWhiteSpace(lines[i - 1]);
            bool nextBlank = i == lines.Length - 1 || string.IsNullOrWhiteSpace(lines[i + 1]);

            if (Regex.IsMatch(trimmed, @"^[-=*_]{3,}$"))
            {
                FlushPara();
                curHtml.AppendLine("<hr/>");
                continue;
            }

            bool isChapterLine = prevBlank && trimmed.Length <= 80 && Regex.IsMatch(
                trimmed,
                @"^(?:Chapter|CHAPTER|Part|PART|Book|BOOK|Prologue|PROLOGUE|Epilogue|EPILOGUE|Act|ACT)\b"
            );
            bool isAllCapsHeading = prevBlank && nextBlank && trimmed.Length is >= 4 and <= 64
                && trimmed.Any(char.IsLetter)
                && !trimmed.Any(char.IsLower);

            if (isChapterLine || isAllCapsHeading)
            {
                if (curHtml.Length > 0 || paraBuf.Length > 0)
                    FlushChap();
                else
                    FlushPara();

                curChapTitle = trimmed;
                curHtml.AppendLine($"<h2>{WebUtility.HtmlEncode(trimmed)}</h2>");
                continue;
            }

            if (paraBuf.Length > 0) paraBuf.Append(' ');
            paraBuf.Append(trimmed);
        }
        FlushChap();

        if (chapters.Count == 0)
        {
            chapters.Add(new DocChapterInput("txt_ch_001", title, WrapXhtml(title, "en", $"<p>{WebUtility.HtmlEncode(title)}</p>"), baseDir));
        }

        return new ParsedDocumentInput(title, author, "en", DeterministicUuid($"txt|{title}|{author}|{stem}"), null, chapters);
    }

    // --- 3. Rich Text Format (.rtf) Parser ---

    private sealed class RtfState
    {
        public bool Bold;
        public bool Italic;
        public int FontSizeHalfPt = 24;
        public char Align = 'l'; // l, c, r, j
        public int UcCount = 1;
        public bool SkipGroup;
        public string InfoTarget = ""; // "title", "author", ""

        public RtfState Clone() => (RtfState)MemberwiseClone();
    }

    public static ParsedDocumentInput ParseRtfFile(string path)
    {
        string rtf = Encoding.ASCII.GetString(File.ReadAllBytes(path));
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);

        string infoTitle = "";
        string infoAuthor = "";

        var stack = new Stack<RtfState>();
        var state = new RtfState();

        var curRuns = new List<(string Text, bool Bold, bool Italic, int Fs)>();
        var rawParas = new List<(char Align, int MaxFs, bool AllBold, List<(string Text, bool Bold, bool Italic)> Runs)>();

        void EmitText(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            if (state.InfoTarget == "title") { infoTitle += s; return; }
            if (state.InfoTarget == "author") { infoAuthor += s; return; }
            if (state.SkipGroup) return;
            curRuns.Add((s, state.Bold, state.Italic, state.FontSizeHalfPt));
        }

        void FlushParagraph()
        {
            if (curRuns.Count == 0) return;
            var merged = new List<(string Text, bool Bold, bool Italic)>();
            int maxFs = 0;
            bool allBold = true;
            var nonWs = 0;
            foreach ((string txt, bool b, bool it, int fs) in curRuns)
            {
                if (!string.IsNullOrWhiteSpace(txt))
                {
                    nonWs += txt.Trim().Length;
                    if (!b) allBold = false;
                    if (fs > maxFs) maxFs = fs;
                }
                if (merged.Count > 0 && merged[^1].Bold == b && merged[^1].Italic == it)
                    merged[^1] = (merged[^1].Text + txt, b, it);
                else
                    merged.Add((txt, b, it));
            }
            if (nonWs > 0)
                rawParas.Add((state.Align, maxFs, allBold && nonWs > 0, merged));
            curRuns.Clear();
        }

        int i = 0;
        int n = rtf.Length;
        bool inInfoGroup = false;
        int infoDepth = -1;

        while (i < n)
        {
            char c = rtf[i];
            if (c is '\r' or '\n')
            {
                i++;
                continue;
            }
            if (c == '{')
            {
                stack.Push(state.Clone());
                state = state.Clone();
                i++;
                // Check destination \* right after {
                if (i + 1 < n && rtf[i] == '\\' && rtf[i + 1] == '*')
                {
                    state.SkipGroup = true;
                    i += 2;
                }
                continue;
            }
            if (c == '}')
            {
                if (inInfoGroup && stack.Count <= infoDepth)
                {
                    inInfoGroup = false;
                    infoDepth = -1;
                }
                if (stack.Count > 0) state = stack.Pop();
                i++;
                continue;
            }
            if (c == '\\')
            {
                i++;
                if (i >= n) break;
                char next = rtf[i];
                if (next is '\\' or '{' or '}')
                {
                    EmitText(next.ToString());
                    i++;
                    continue;
                }
                if (next == '~') { EmitText("\u00A0"); i++; continue; }
                if (next == '-') { i++; continue; }
                if (next == '_') { EmitText("-"); i++; continue; }
                if (next == '\'')
                {
                    if (i + 2 < n && TryHexByte(rtf[i + 1], rtf[i + 2], out byte hb))
                    {
                        EmitText(DecodeWin1252Byte(hb).ToString());
                        i += 3;
                    }
                    else
                    {
                        i++;
                    }
                    continue;
                }
                if (next is '\r' or '\n')
                {
                    FlushParagraph();
                    i++;
                    continue;
                }

                // Control word
                int wordStart = i;
                while (i < n && char.IsAsciiLetter(rtf[i])) i++;
                string word = rtf[wordStart..i];

                int? param = null;
                if (i < n && (rtf[i] == '-' || char.IsAsciiDigit(rtf[i])))
                {
                    int pStart = i;
                    if (rtf[i] == '-') i++;
                    while (i < n && char.IsAsciiDigit(rtf[i])) i++;
                    if (int.TryParse(rtf[pStart..i], out int pv)) param = pv;
                }
                if (i < n && rtf[i] == ' ') i++;

                if (word == "info")
                {
                    inInfoGroup = true;
                    infoDepth = stack.Count;
                    state.SkipGroup = true;
                    continue;
                }
                if (inInfoGroup && word is "title" or "author")
                {
                    state.InfoTarget = word;
                    state.SkipGroup = false;
                    continue;
                }
                if (word is "fonttbl" or "colortbl" or "stylesheet" or "pict" or "object" or "header" or "footer"
                    or "headerl" or "headerr" or "headerf" or "footerl" or "footerr" or "footerf"
                    or "listtable" or "listoverridetable" or "revtbl" or "generator" or "xmlnstbl" or "fldinst")
                {
                    state.SkipGroup = true;
                    continue;
                }

                if (state.SkipGroup && string.IsNullOrEmpty(state.InfoTarget)) continue;

                switch (word)
                {
                    case "par" or "sect": FlushParagraph(); break;
                    case "line": EmitText("\n"); break;
                    case "tab": EmitText("    "); break;
                    case "emdash": EmitText("\u2014"); break;
                    case "endash": EmitText("\u2013"); break;
                    case "lquote": EmitText("\u2018"); break;
                    case "rquote": EmitText("\u2019"); break;
                    case "ldblquote": EmitText("\u201C"); break;
                    case "rdblquote": EmitText("\u201D"); break;
                    case "bullet": EmitText("\u2022"); break;
                    case "b": state.Bold = (param ?? 1) != 0; break;
                    case "i": state.Italic = (param ?? 1) != 0; break;
                    case "fs": state.FontSizeHalfPt = param ?? 24; break;
                    case "ql": state.Align = 'l'; break;
                    case "qc": state.Align = 'c'; break;
                    case "qr": state.Align = 'r'; break;
                    case "qj": state.Align = 'j'; break;
                    case "pard":
                        state.Align = 'l';
                        break;
                    case "plain":
                        state.Bold = false;
                        state.Italic = false;
                        state.FontSizeHalfPt = 24;
                        break;
                    case "uc":
                        state.UcCount = Math.Max(0, param ?? 1);
                        break;
                    case "u" when param.HasValue:
                    {
                        int cp = param.Value < 0 ? param.Value + 65536 : param.Value;
                        EmitText(char.ConvertFromUtf32(cp));
                        // Skip UcCount replacement chars
                        int skipped = 0;
                        while (skipped < state.UcCount && i < n)
                        {
                            if (rtf[i] == '{' || rtf[i] == '}') break;
                            if (rtf[i] == '\\' && i + 3 < n && rtf[i + 1] == '\'')
                                i += 4;
                            else
                                i++;
                            skipped++;
                        }
                        break;
                    }
                }
                continue;
            }

            EmitText(c.ToString());
            i++;
        }
        FlushParagraph();

        string title = infoTitle.Trim();
        string author = infoAuthor.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = stem;
        if (string.IsNullOrWhiteSpace(author)) author = "Unknown";

        var chapters = new List<DocChapterInput>();
        var chapHtml = new StringBuilder();
        string curChapTitle = title;
        int chNum = 0;

        void FlushRtfChap()
        {
            string inner = chapHtml.ToString().Trim();
            if (string.IsNullOrEmpty(inner)) return;
            chNum++;
            chapters.Add(new DocChapterInput($"rtf_ch_{chNum:D3}", curChapTitle, WrapXhtml(curChapTitle, "en", inner), baseDir));
            chapHtml.Clear();
        }

        foreach (var (align, maxFs, allBold, runs) in rawParas)
        {
            string plain = string.Concat(runs.Select(r => r.Text)).Trim();
            if (string.IsNullOrWhiteSpace(plain)) continue;

            var innerSb = new StringBuilder();
            foreach ((string txt, bool b, bool it) in runs)
            {
                string esc = WebUtility.HtmlEncode(txt).Replace("\n", "<br/>");
                if (b && it) innerSb.Append($"<strong><em>{esc}</em></strong>");
                else if (b) innerSb.Append($"<strong>{esc}</strong>");
                else if (it) innerSb.Append($"<em>{esc}</em>");
                else innerSb.Append(esc);
            }

            if (maxFs >= 34 && plain.Length <= 100)
            {
                if (chapHtml.Length > 0) FlushRtfChap();
                curChapTitle = plain;
                chapHtml.AppendLine($"<h1>{WebUtility.HtmlEncode(plain)}</h1>");
            }
            else if (maxFs >= 28 && allBold && plain.Length <= 100)
            {
                chapHtml.AppendLine($"<h2>{WebUtility.HtmlEncode(plain)}</h2>");
            }
            else
            {
                string cls = align == 'c' ? " class=\"center\"" : align == 'r' ? " class=\"right\"" : "";
                chapHtml.AppendLine($"<p{cls}>{innerSb}</p>");
            }
        }
        FlushRtfChap();

        if (chapters.Count == 0)
        {
            chapters.Add(new DocChapterInput("rtf_ch_001", title, WrapXhtml(title, "en", $"<p>{WebUtility.HtmlEncode(title)}</p>"), baseDir));
        }

        return new ParsedDocumentInput(title, author, "en", DeterministicUuid($"rtf|{title}|{author}|{stem}"), null, chapters);
    }

    // --- Shared Text & XML Helpers ---

    private static string WrapXhtml(string title, string lang, string bodyInner)
        => $"""
           <?xml version="1.0" encoding="utf-8"?>
           <html xmlns="http://www.w3.org/1999/xhtml" xml:lang="{WebUtility.HtmlEncode(lang)}">
           <head><title>{WebUtility.HtmlEncode(title)}</title></head>
           <body>
           {bodyInner}
           </body>
           </html>
           """;

    private static string ReadTextUtf8OrWin1252(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var sb = new StringBuilder(bytes.Length);
            foreach (byte b in bytes) sb.Append(DecodeWin1252Byte(b));
            return sb.ToString();
        }
    }

    private static char DecodeWin1252Byte(byte b)
    {
        if (b is >= 0x80 and <= 0x9F) return Win1252High[b - 0x80];
        return (char)b;
    }

    private static bool TryHexByte(char hi, char lo, out byte val)
    {
        val = 0;
        int a = HexVal(hi), b = HexVal(lo);
        if (a < 0 || b < 0) return false;
        val = (byte)((a << 4) | b);
        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    private static string DeterministicUuid(string seed)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));
        return $"urn:uuid:{new Guid(hash):D}";
    }
}
