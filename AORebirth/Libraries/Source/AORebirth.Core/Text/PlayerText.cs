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
        /// A web page a bot may link: http or https and address characters only. Anything else could open a file or a program, end the
        /// command, or (an "@") hide the real host (bug #1332). Nothing in it may become such a character when it is decoded:
        /// <list type="bullet">
        /// <item>percent codes only past the host, none of a control character, a quote, "&lt;", "&gt;" or a backslash, and no
        /// encoded "%" in front of what could be another code (request 248);</item>
        /// <item>"&amp;amp;" is the only entity, whatever part of another is percent encoded;</item>
        /// <item>"~" never in front of "&amp;", which would start a client text reference.</item>
        /// </list>
        /// </summary>
        const string WebAddress = "https?://[a-z0-9][a-z0-9._:-]{0,250}"
            + "(?:[/?#](?:[a-z0-9._/?=#:+,!*()|;-]|~(?!&|%26)|&(?:amp;)?(?!" + EntityRest + ")"
            + "|%(?![01]|7f|22|27|3c|3e|5c|25[0-9a-f%]|7e(?:&|%26)|26" + EntityRest + ")[0-9a-f]{2}){0,500})?";

        /// <summary>What makes an "&amp;" in front of it an entity.</summary>
        const string EntityRest = "(?:[a-z0-9#]|%[0-9a-f]{2})+(?:;|%3b)";

        /// <summary>
        /// A chat bot's menu entry: a tell to a character (without a text it only opens the chat with them), a map waypoint or a web
        /// page (<see cref="WebAddress"/>), and nothing else. No second command (the client splits on a backslash), and no tell
        /// that itself starts a command.
        /// </summary>
        static readonly Regex BotTellLink = new Regex(
            Start + "([\"'])chatcmd:///(?:tell [a-z0-9-]{3,20}(?: [a-z0-9!+][^\"'<>\\\\~%\\x00-\\x1f]*)?|waypoint [0-9. ]{1,40}|start " + WebAddress + ")\\1\\s*>", Options);

        /// <summary>
        /// The Lost Eden client's shared map pins (names and positions, packed as base64url) and the link to the reader's
        /// own panel of a name. Neither carries anything of the sender's that can run.
        /// </summary>
        static readonly Regex PinOrOwnPanelLink = new Regex(
            Start + "([\"'])(?:lepins://v[12]z/[a-z0-9_-]+|lepanel://open/[^\"'<>\\\\~%\\x00-\\x1f]{1,64})\\1\\s*>", Options);

        /// <summary>
        /// A Lost Eden client panel written by the sender, whole or one piece of several. Opening it runs nothing, but a
        /// button in it runs the command it holds when pressed, without showing it. The page is packed (and may be split
        /// over lines), so its buttons cannot be checked here: who may read one is the caller's choice.
        /// </summary>
        static readonly Regex PanelLink = new Regex(
            Start + "([\"'])lepanel://(?:v1z/|v1p/[a-z0-9_-]{1,64}/[0-9]{1,5}/[0-9]{1,5}/)[a-z0-9_-]+\\1\\s*>", Options);

        /// <summary>
        /// A chat line safe to show: item links, map pins and text windows stay, every other link and every client text
        /// reference ("~&amp;", expanded before links are read) is broken. <paramref name="botMenus"/> keeps a bot's tell
        /// links. <paramref name="panels"/> keeps panels, for a line whose staff readers are given the line without them.
        /// </summary>
        public static string Line(string text, bool botMenus = false, bool panels = false)
        {
            if (string.IsNullOrEmpty(text) || (text.IndexOf('<') < 0 && text.IndexOf("~&", StringComparison.Ordinal) < 0))
            {
                return text;
            }

            char[] clean = null;
            for (int i = 0; i < text.Length; i++)
            {
                char replacement;
                if (text[i] == '<' && StartsLink(text, i) && !IsHarmless(text, i, botMenus, panels))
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

        static bool IsHarmless(string text, int start, bool botMenus, bool panels)
        {
            return ItemLink.IsMatch(text, start) || WindowLink.IsMatch(text, start) || PinOrOwnPanelLink.IsMatch(text, start)
                || (botMenus && BotTellLink.IsMatch(text, start)) || (panels && PanelLink.IsMatch(text, start));
        }
    }
}
