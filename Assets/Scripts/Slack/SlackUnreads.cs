using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Claudio.Slack
{
    /// <summary>One unread Slack message (parsed from conversations_unreads CSV).</summary>
    public struct SlackDm
    {
        public string id;       // MsgID (Slack ts) — unique, used for dedup
        public string sender;   // best display name
        public string text;     // cleaned message text
        public string channel;  // DM channel id
    }

    /// <summary>
    /// Parses the CSV returned by the Slack MCP `conversations_unreads` tool. The output is a
    /// "[…]" status banner, a blank line, a header row (MsgID,UserID,UserName,RealName,Channel,
    /// ThreadTs,Text,Time,Permalink,…), then one row per message (RFC4180 quoting, so a Text
    /// field may contain commas and newlines).
    /// </summary>
    public static class SlackUnreads
    {
        public static List<SlackDm> Parse(string csv)
        {
            var result = new List<SlackDm>();
            if (string.IsNullOrEmpty(csv)) return result;

            int h = csv.IndexOf("MsgID,", System.StringComparison.Ordinal); // skip the banner; start at the header
            if (h < 0) return result;
            var rows = ParseCsv(csv.Substring(h));
            if (rows.Count < 2) return result;

            var header = rows[0];
            int iId = Col(header, "MsgID"), iUser = Col(header, "UserName"), iReal = Col(header, "RealName"),
                iText = Col(header, "Text"), iChan = Col(header, "Channel");
            if (iId < 0 || iText < 0) return result;

            for (int r = 1; r < rows.Count; r++)
            {
                var row = rows[r];
                string id = Get(row, iId);
                if (string.IsNullOrWhiteSpace(id)) continue;
                string sender = Get(row, iReal);
                if (string.IsNullOrWhiteSpace(sender)) sender = Get(row, iUser);
                result.Add(new SlackDm
                {
                    id = id.Trim(),
                    sender = string.IsNullOrWhiteSpace(sender) ? "Someone" : sender.Trim(),
                    text = Clean(Get(row, iText)),
                    channel = Get(row, iChan),
                });
            }
            return result;
        }

        private static int Col(string[] header, string name)
        {
            for (int i = 0; i < header.Length; i++) if (header[i].Trim() == name) return i;
            return -1;
        }

        private static string Get(string[] row, int i) => (i >= 0 && i < row.Length) ? row[i] : "";

        // RFC4180-ish CSV parser: handles quoted fields with embedded commas/newlines and "" escapes.
        private static List<string[]> ParseCsv(string text)
        {
            var rows = new List<string[]>();
            var cur = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false, any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else sb.Append(c);
                }
                else if (c == '"') { inQuotes = true; any = true; }
                else if (c == ',') { cur.Add(sb.ToString()); sb.Clear(); any = true; }
                else if (c == '\r') { /* skip */ }
                else if (c == '\n') { cur.Add(sb.ToString()); sb.Clear(); rows.Add(cur.ToArray()); cur = new List<string>(); any = false; }
                else { sb.Append(c); any = true; }
            }
            if (any || sb.Length > 0 || cur.Count > 0) { cur.Add(sb.ToString()); rows.Add(cur.ToArray()); }
            return rows;
        }

        // Make Slack message text speakable: resolve <url|label>/<@user> markup, drop emoji codes, unescape.
        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Regex.Replace(s, @"<https?://[^>|]+\|([^>]+)>", "$1"); // <url|label> -> label
            s = Regex.Replace(s, @"<https?://[^>]+>", "a link");        // <url> -> "a link"
            s = Regex.Replace(s, @"<@[^>|]+\|([^>]+)>", "@$1");          // <@U123|name> -> @name
            s = Regex.Replace(s, @"<@[^>]+>", "someone");               // <@U123> -> someone
            s = Regex.Replace(s, @"<#[^>|]+\|([^>]+)>", "#$1");          // <#C123|chan> -> #chan
            s = Regex.Replace(s, @"<[^>]+>", "");                        // strip any other <...>
            s = Regex.Replace(s, @":[a-z0-9_+\-]+:", "");               // :emoji: -> (nothing)
            s = s.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }
    }
}
