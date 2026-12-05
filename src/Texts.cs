// Copied-text history and saved texts (snippets) grouped by category.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ScreenshotKeeper
{
    /// <summary>One piece of text that was copied.</summary>
    sealed class TextItem
    {
        public long Id;
        public DateTime Created;
        public string Text = "";

        public string Preview { get { return TextUtil.OneLine(Text, 300); } }
    }

    /// <summary>Everything you copied, newest first. Copying the same text again moves it to the top.</summary>
    sealed class TextHistory
    {
        public const int MaxItems = 5000;
        public const int MaxLength = 200000;          // longer copies are not kept
        public const int MaxTotalLength = 5000000;    // keeps texts.txt at a few MB

        readonly List<TextItem> items = new List<TextItem>();
        long nextId = 1;

        public List<TextItem> Items { get { return items; } }

        public void Load()
        {
            items.Clear();
            try
            {
                if (File.Exists(Paths.TextsFile))
                {
                    foreach (string line in File.ReadAllLines(Paths.TextsFile, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split(new[] { '\t' }, 3);
                        long id, ticks;
                        if (p.Length < 3 || !TextCodec.TryLong(p[0], out id) || !TextCodec.TryLong(p[1], out ticks)) continue;
                        TextItem t = new TextItem();
                        t.Id = id;
                        t.Created = new DateTime(ticks, DateTimeKind.Local);
                        t.Text = TextCodec.Unescape(p[2]);
                        if (t.Text.Length > 0) items.Add(t);
                    }
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
            nextId = items.Count == 0 ? 1 : items.Max(i => i.Id) + 1;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ScreenshotKeeper texts v1: id, created ticks, text (escaped)\r\n");
            foreach (TextItem t in items)
            {
                sb.Append(t.Id.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(t.Created.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(TextCodec.Escape(t.Text)).Append("\r\n");
            }
            try { Util.WriteAllTextAtomic(Paths.TextsFile, sb.ToString()); }
            catch (Exception ex) { Util.Log(ex); }
        }

        /// <summary>Adds a copied text. If it is already in the list it just moves to the top.</summary>
        public TextItem Add(string text, out bool isNew)
        {
            TextItem existing = items.FirstOrDefault(i => i.Text == text);
            if (existing != null)
            {
                existing.Created = DateTime.Now;
                isNew = false;
                Save();
                return existing;
            }

            TextItem t = new TextItem();
            t.Id = nextId++;
            t.Created = DateTime.Now;
            t.Text = text;
            items.Add(t);
            TrimToLimits();
            isNew = true;
            Save();
            return t;
        }

        /// <summary>Drops the oldest texts when there are too many, or they are too big all together.</summary>
        void TrimToLimits()
        {
            long total = items.Sum(i => (long)i.Text.Length);
            if (items.Count <= MaxItems && total <= MaxTotalLength) return;
            List<TextItem> oldestFirst = items.OrderBy(i => i.Created).ToList();
            int count = items.Count;
            foreach (TextItem old in oldestFirst)
            {
                if (count <= 1 || (count <= MaxItems && total <= MaxTotalLength)) break;
                items.Remove(old);
                count--;
                total -= old.Text.Length;
            }
        }

        public void Remove(IEnumerable<TextItem> list)
        {
            foreach (TextItem t in list.ToList()) items.Remove(t);
            Save();
        }

        public int RemoveOlderThan(DateTime cutoff)
        {
            int n = items.RemoveAll(i => i.Created < cutoff);
            if (n > 0) Save();
            return n;
        }
    }

    /// <summary>A text you chose to keep, with a name and a category.</summary>
    sealed class Snippet
    {
        public long Id;
        public DateTime Created;
        public string Category = "";
        public string Name = "";
        public string Text = "";

        public string Title { get { return Name.Length > 0 ? Name : TextUtil.OneLine(Text, 60); } }

        public bool Matches(string q)
        {
            return Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   Text.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   Category.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>Saved texts. They are never deleted automatically.</summary>
    sealed class SnippetStore
    {
        readonly List<Snippet> items = new List<Snippet>();
        long nextId = 1;

        public List<Snippet> Items { get { return items; } }

        public List<string> Categories
        {
            get
            {
                return items.Select(s => s.Category).Where(c => c.Length > 0)
                            .Distinct(StringComparer.CurrentCultureIgnoreCase)
                            .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
        }

        public void Load()
        {
            items.Clear();
            try
            {
                if (File.Exists(Paths.SnippetsFile))
                {
                    foreach (string line in File.ReadAllLines(Paths.SnippetsFile, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split(new[] { '\t' }, 5);
                        long id, ticks;
                        if (p.Length < 5 || !TextCodec.TryLong(p[0], out id) || !TextCodec.TryLong(p[1], out ticks)) continue;
                        Snippet s = new Snippet();
                        s.Id = id;
                        s.Created = new DateTime(ticks, DateTimeKind.Local);
                        s.Category = CleanLabel(TextCodec.Unescape(p[2]));
                        s.Name = CleanLabel(TextCodec.Unescape(p[3]));
                        s.Text = TextCodec.Unescape(p[4]);
                        items.Add(s);
                    }
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
            nextId = items.Count == 0 ? 1 : items.Max(i => i.Id) + 1;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ScreenshotKeeper saved texts v1: id, created ticks, category, name, text (escaped)\r\n");
            foreach (Snippet s in items)
            {
                sb.Append(s.Id.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(s.Created.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(TextCodec.Escape(s.Category)).Append('\t')
                  .Append(TextCodec.Escape(s.Name)).Append('\t')
                  .Append(TextCodec.Escape(s.Text)).Append("\r\n");
            }
            try { Util.WriteAllTextAtomic(Paths.SnippetsFile, sb.ToString()); }
            catch (Exception ex) { Util.Log(ex); }
        }

        public Snippet Add(string category, string name, string text)
        {
            Snippet s = new Snippet();
            s.Id = nextId++;
            s.Created = DateTime.Now;
            s.Category = CleanLabel(category);
            s.Name = CleanLabel(name);
            s.Text = text ?? "";
            items.Add(s);
            Save();
            return s;
        }

        public void Update(Snippet s, string category, string name, string text)
        {
            s.Category = CleanLabel(category);
            s.Name = CleanLabel(name);
            s.Text = text ?? "";
            Save();
        }

        public void Remove(IEnumerable<Snippet> list)
        {
            foreach (Snippet s in list.ToList()) items.Remove(s);
            Save();
        }

        /// <summary>Renames a category (or merges it into another one with that name).</summary>
        public void RenameCategory(string oldName, string newName)
        {
            newName = CleanLabel(newName);
            foreach (Snippet s in items)
                if (string.Equals(s.Category, oldName, StringComparison.CurrentCultureIgnoreCase))
                    s.Category = newName;
            Save();
        }

        /// <summary>Removes a category; its texts stay, without a category.</summary>
        public void ClearCategory(string name)
        {
            RenameCategory(name, "");
        }

        /// <summary>The category name as already spelled, if one with the same name (ignoring case) exists.</summary>
        public string CanonicalCategory(string name)
        {
            name = CleanLabel(name);
            string existing = Categories.FirstOrDefault(c => string.Equals(c, name, StringComparison.CurrentCultureIgnoreCase));
            return existing ?? name;
        }

        public static string CleanLabel(string s)
        {
            return Library.CleanName(s);
        }
    }

    /// <summary>Stores text with tabs and new lines on a single line of a file.</summary>
    static class TextCodec
    {
        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\0': break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        public static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s ?? "";
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                char n = s[++i];
                switch (n)
                {
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    default: sb.Append(n); break;
                }
            }
            return sb.ToString();
        }

        public static bool TryLong(string s, out long v)
        {
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        }
    }

    static class TextUtil
    {
        public const char RLM = '‏';

        public static bool IsArabic(char c)
        {
            return (c >= '؀' && c <= 'ۿ') || (c >= 'ݐ' && c <= 'ݿ') ||
                   (c >= 'ࢠ' && c <= 'ࣿ') || (c >= 'ﭐ' && c <= '﷿') ||
                   (c >= 'ﹰ' && c <= '﻿');
        }

        public static bool HasArabic(string s)
        {
            if (s == null) return false;
            foreach (char c in s)
                if (IsArabic(c)) return true;
            return false;
        }

        /// <summary>
        /// True when a paragraph should read right-to-left: it has Arabic, and the Arabic is not
        /// just a word or two inside English. Code between backticks and web links don't count.
        /// </summary>
        public static bool IsMostlyArabic(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            int arabic, latin;
            if (!CountLetters(s, true, out arabic, out latin))
                CountLetters(s, false, out arabic, out latin);   // an unclosed ` - count everything
            return arabic > 0 && arabic * 3 >= latin;
        }

        static bool CountLetters(string s, bool skipCode, out int arabic, out int latin)
        {
            arabic = latin = 0;
            bool inCode = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (skipCode && c == '`') { inCode = !inCode; continue; }
                if (inCode) continue;
                if ((c == 'h' || c == 'H') && string.Compare(s, i, "http", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    while (i + 1 < s.Length && !char.IsWhiteSpace(s[i + 1]) && s[i + 1] != ')') i++;
                    continue;
                }
                if (IsArabic(c)) { if (char.IsLetter(c)) arabic++; }
                else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) latin++;
            }
            return !inCode;
        }

        /// <summary>The text on one line (new lines shown as a dot), cut to <paramref name="max"/> characters.</summary>
        public static string OneLine(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(Math.Min(s.Length, max + 8));
            bool space = false, newline = false, cut = false;
            foreach (char c in s)
            {
                if (sb.Length >= max) { cut = true; break; }
                if (c == '\n' || c == '\r') { newline = true; continue; }
                if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = true; continue; }
                if (sb.Length > 0)
                {
                    if (newline) sb.Append("  ·  ");
                    else if (space) sb.Append(' ');
                }
                space = newline = false;
                sb.Append(c);
            }
            string r = sb.ToString();
            if (r.Length > max) r = r.Substring(0, max);
            return cut ? r + "…" : r;
        }
    }
}
