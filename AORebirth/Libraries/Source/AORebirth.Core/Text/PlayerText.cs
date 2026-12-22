namespace AORebirth.Core.Text
{
    using System;
    using System.Text.RegularExpressions;

    /// <summary>
    /// Text one player writes and another player's client shows. The client runs any slash command named by a chatcmd link
    /// inside an info window without asking, and a text:// link in a chat line opens such a window, so a line could make
    /// the reader (a GM included) run a command. Only links that cannot do that survive.
    /// <para>
    /// Every link the client could follow, at any nesting depth, starts with a raw "&lt;" and "a": it decodes no entities.
    /// So every such start in the text is either one exact harmless form or loses its "&lt;". Characters are replaced one
    /// for one, never removed: the text keeps its length, and nothing new can be formed by joining what was around them.
    /// </para>
    /// </summary>
    public static class PlayerText
    {
        /// <summary>
        /// The longest line relayed, in characters. Item links are about 60 and a bot's largest window about 8,000; past
        /// this the line is dropped, long before a packet's 16-bit length could overflow.
        /// </summary>
        public const int MaxLineLength = 16384;

        const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled;

        /// <summary>The tag up to its one href value, with the plain style bots put before it.</summary>
        const string Start = "\\G<a\\s+(?:style=(?:\"[a-z0-9:;# -]*\"|'[a-z0-9:;# -]*')\\s+)?href=";

        /// <summary>An item (itemref), nano, perk and similar (itemid) or character name (user) link.</summary>
        static readonly Regex ItemLink = new Regex(
            Start + "([\"'])(?:itemref://[0-9]{1,10}/[0-9]{1,10}/[0-9]{1,10}|itemid://[0-9]{1,10}/[0-9]{1,10}|user://[a-z0-9-]{1,20})\\1\\s*>",
            Options);

        /// <summary>
        /// A link that opens a window of text. One plain quoted value and nothing after it: the client joins the values of
        /// a repeated href. A backslash before a quote would end the value elsewhere than it looks. What it holds is
        /// checked like the rest, as every "&lt;" in it is.
        /// </summary>
        static readonly Regex WindowLink = new Regex(Start + "(?:\"text://[^\"\\\\]*\"|'text://[^'\\\\]*')\\s*>", Options);

        /// <summary>
        /// A chat bot's menu entry: a tell to a character or a map waypoint, and nothing else. No second command (the client splits on a
        /// backslash), and no tell that itself starts a command.
        /// </summary>
        static readonly Regex BotTellLink = new Regex(
            Start + "([\"'])chatcmd:///(?:tell [a-z0-9-]{3,20} [a-z0-9!+][^\"'<>\\\\~%\\x00-\\x1f]*|waypoint [0-9. ]{1,40})\\1\\s*>", Options);

        /// <summary>
        /// A chat line safe to show: item links and text windows stay, every other link and every client text reference
        /// ("~&amp;", expanded before links are read) is broken. <paramref name="botMenus"/> keeps a bot's tell links.
        /// </summary>
        public static string Line(string text, bool botMenus = false)
        {
            if (string.IsNullOrEmpty(text) || (text.IndexOf('<') < 0 && text.IndexOf("~&", StringComparison.Ordinal) < 0))
            {
                return text;
            }

            char[] clean = null;
            for (int i = 0; i < text.Length; i++)
            {
                char replacement;
                if (text[i] == '<' && StartsLink(text, i) && !IsHarmless(text, i, botMenus))
                {
                    replacement = '(';
                }
                else if (text[i] == '&' && i > 0 && text[i - 1] == '~')
                {
                    replacement = ' ';
                }
                else
                {
                    continue;
                }

                clean = clean ?? text.ToCharArray();
                clean[i] = replacement;
            }

            return clean == null ? text : new string(clean);
        }

        /// <summary>Text that carries no markup at all (organization texts, which the client opens as a window).</summary>
        public static string Plain(string text)
        {
            return string.IsNullOrEmpty(text)
                ? text
                : text.Replace('<', '(').Replace('>', ')').Replace("~&", "~ ");
        }

        /// <summary>
        /// "&lt;" and then an "a", past any blank or unprintable character: wider than the client's own rule, so an odd
        /// byte between the two gains nothing. A closing tag ("&lt;/a&gt;") starts no link.
        /// </summary>
        static bool StartsLink(string text, int start)
        {
            int i = start + 1;
            while (i < text.Length && (text[i] <= ' ' || text[i] > '~'))
            {
                i++;
            }

            return i < text.Length && (text[i] == 'a' || text[i] == 'A');
        }

        static bool IsHarmless(string text, int start, bool botMenus)
        {
            return ItemLink.IsMatch(text, start) || WindowLink.IsMatch(text, start) || (botMenus && BotTellLink.IsMatch(text, start));
        }
    }
}
