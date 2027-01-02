namespace ZoneEngine_New.Tests;

using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using AORebirth.Core.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// A player's line could hold a link that, clicked, ran any slash command on the reader's client without asking: a GM who
/// opened a "loot list" granted the sender a role. Links that can do that are broken, the ones players use are kept.
/// </summary>
[TestClass]
public sealed class PlayerTextTests
{
    [DataTestMethod]
    [DataRow("hello <3 a > b, 5<a")]
    [DataRow("<a href=\"itemref://123/456/200\">Gun</a>")]
    [DataRow("<A HREF='itemref://123/456/200'>Gun</A>")]
    [DataRow("<a href=\"itemid://53019/29093\">Nano</a>")]
    [DataRow("<a href=\"user://Somebody\">Somebody</a>")]
    [DataRow("<a href=\"text://<font color='#00ff00'>Loot</font><br><a href='itemref://1/2/3'>Gun</a>\">Loot</a>")]
    [DataRow("<font color=#ff0000>red</font> <br> <img src=rdb://1234>")]
    public void OrdinaryTextAndHarmlessLinksStay(string text)
    {
        // "5<a" at the very end opens a tag nothing closes; it is broken like any other unknown one.
        string expected = text.EndsWith("5<a", StringComparison.Ordinal) ? text.Replace("5<a", "5(a") : text;
        Assert.AreEqual(expected, PlayerText.Line(text));
    }

    [DataTestMethod]
    [DataRow("<a href=\"text://<a href='chatcmd:///role grant evil admin'>Loot</a>\">Click</a>")]
    [DataRow("<a href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href=chatcmd:///camp>x</a>")]
    [DataRow("<A\tHREF = \"CHATCMD:///camp\">x</a>")]
    [DataRow("<a x=1 href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href='text://' href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href='itemref://1/2/3' href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href=\"text://x\\\"chatcmd:///camp\">x</a>")]
    [DataRow("<a href='charref://1/2/chatcmd:///camp'>x</a>")]
    [DataRow("<\u0001a href='chatcmd:///camp'>x</a>")]
    [DataRow("<\u00a0a href='chatcmd:///camp'>x</a>")]
    [DataRow("<<a href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href='chatcmd:///tell Bot hi\\n /camp'>x</a>")]
    [DataRow("<a href='chatcmd:///tell Bot hi\n/camp'>x</a>")]
    [DataRow("<a href='chatcmd:///tell Bot hi\r/camp'>x</a>")]
    [DataRow("~&!!!abc~<a href='chatcmd:///camp'>")]
    public void NoLinkThatRunsACommandSurvives(string text)
    {
        foreach (bool bot in new[] { false, true })
        {
            string clean = PlayerText.Line(text, bot);
            Assert.AreEqual(text.Length, clean.Length, "the packet's lengths stay right");
            Assert.IsFalse(RunsACommand(clean), clean);
            Assert.IsFalse(clean.Contains("~&", StringComparison.Ordinal));
            Assert.AreEqual(clean, PlayerText.Line(clean, bot), "cleaning again changes nothing");
        }
    }

    /// <summary>Team request #212: the Lost Eden client's shared pins and panels arrived as raw text.</summary>
    [DataTestMethod]
    [DataRow("<a href=\"lepins://v1z/YwvOLsrPT2eUDk5MLMtMzi72TSzQL4aycxML9EoqShjZIIoY2N6sY15xnwUA\">Pins: Skroog</a>")]
    [DataRow("<a href='lepins://v2z/Ab-_9'>Pins</a>")]
    [DataRow("<a href=\"lepanel://open/Raid timers\">Mine</a>")]
    [DataRow("<a href=\"text://Pins: <a href='lepins://v1z/Ab-_9'>x</a> <a href='lepanel://open/raid'>y</a>\">Window</a>")]
    public void SharedPinsAndTheReadersOwnPanelsStay(string text)
    {
        Assert.AreEqual(text, PlayerText.Line(text));
        Assert.AreEqual(text, PlayerText.Line(text, botMenus: true));
    }

    [DataTestMethod]
    [DataRow("<a href=\"lepanel://v1z/Ab-_9\">Panel</a>")]
    [DataRow("<a href='lepanel://v1p/a1B2/2/10/Ab-_9'>Panel</a>")]
    [DataRow("<a href=\"text://<a href='lepanel://v1z/Ab-_9'>x</a>\">Window</a>")]
    public void ASendersPanelStaysOnlyWhereItIsAskedFor(string text)
    {
        Assert.AreEqual(text, PlayerText.Line(text, panels: true));
        string without = PlayerText.Line(text, botMenus: true);
        Assert.AreEqual(text.Length, without.Length);
        StringAssert.Contains(without, "(a href");
        Assert.IsFalse(Regex.IsMatch(without, "<a href=.lepanel"), without);
    }

    [DataTestMethod]
    [DataRow("<a href='lepins://v1z/'>x</a>")]
    [DataRow("<a href='lepins://v3z/abc'>x</a>")]
    [DataRow("<a href='lepins://v1z/abc' href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href='lepins://v1z/abc\\chatcmd:///camp'>x</a>")]
    [DataRow("<a href='lepanel://v1/page text'>x</a>")]
    [DataRow("<a href='lepanel://v1z/a b'>x</a>")]
    [DataRow("<a href='lepanel://v1p/id/1/chatcmd:///camp'>x</a>")]
    [DataRow("<a href='lepanel://open/x\\chatcmd:///camp'>x</a>")]
    [DataRow("<a href='lepanel://open/x' href='chatcmd:///camp'>x</a>")]
    [DataRow("<a href='lepanel://other/x'>x</a>")]
    public void NothingElseDressedAsAPinOrPanelSurvives(string text)
        => Assert.IsFalse(PlayerText.Line(text, botMenus: true, panels: true).Contains("<a", StringComparison.Ordinal));

    [TestMethod]
    public void OnlyABotsMenusMaySendATell()
    {
        const string Menu = "<a href=\"text://<a href='chatcmd:///tell Helpbot !help raid'>raid</a> <a href='chatcmd:///waypoint 100 200 570'>map</a>\">Help</a>";
        Assert.AreEqual(Menu, PlayerText.Line(Menu, botMenus: true));
        Assert.IsFalse(RunsACommand(PlayerText.Line(Menu)));
        foreach (string forged in new[] { "tell Helpbot .role grant x admin", "tell Helpbot /camp", "tell Helpbot  .x", "camp", "tellx y z" })
            Assert.IsFalse(RunsACommand(PlayerText.Line("<a href='chatcmd:///" + forged + "'>x</a>", botMenus: true)), forged);
    }

    /// <summary>
    /// Team request 248: a bot's "tell me" link with no text (the client opens a tell to it), and its links with an encoded
    /// space, an accent, an e-mail or an ampersand in the address, arrived as raw text.
    /// </summary>
    [DataTestMethod]
    [DataRow("tell Helpbot")]
    [DataRow("start https://example.net/file%20name.pdf")]
    [DataRow("start https://example.net/caf%C3%A9?q=a%40b.net")]
    [DataRow("start https://example.net/search?a=1&amp;b=2;c=3")]
    [DataRow("start https://example.net/~user/page?x=~y&z=1")]
    [DataRow("start https://example.net/a%2Fb%3D1%26c#part-2")]
    public void ABotsBareTellAndEncodedAddressesStay(string command)
    {
        foreach (string line in new[]
                 {
                     "<a href='chatcmd:///" + command + "'>x</a>", "<a href=\"chatcmd:///" + command + "\">x</a>",
                     "<a href=\"text://<a href='chatcmd:///" + command + "'>x</a>\">Window</a>"
                 })
        {
            Assert.AreEqual(line, PlayerText.Line(line, botMenus: true));
            Assert.IsFalse(RunsACommand(PlayerText.Line(line)), "a player's own line runs nothing");
        }
    }

    [DataTestMethod]
    // What a tell without text must not become.
    [DataRow("tell Helpbot\\camp")]
    [DataRow("tell Helpbot/camp")]
    [DataRow("tell Helpbot\\n/camp")]
    [DataRow("tell Helpbot\n/camp")]
    [DataRow("tell Helpbot\n")]
    [DataRow("tell Helpbot&#10;/camp")]
    [DataRow("tell Helpbot%0a/camp")]
    [DataRow("tell Helpbot~&")]
    [DataRow("tell H")]
    [DataRow("tell ")]
    [DataRow("tell")]
    // A backslash, a quote, a line end or markup, however it is written: %5c, %250a (decoded twice), &#92;, &quot;.
    [DataRow("start https://a.net/%5c/camp")]
    [DataRow("start https://a.net/%5Ccamp")]
    [DataRow("start https://a.net/%0d/camp")]
    [DataRow("start https://a.net/%00")]
    [DataRow("start https://a.net/%1f")]
    [DataRow("start https://a.net/%7f")]
    [DataRow("start https://a.net/%22")]
    [DataRow("start https://a.net/%27")]
    [DataRow("start https://a.net/%3ca%3e")]
    [DataRow("start https://a.net/%250a/camp")]
    [DataRow("start https://a.net/%25%30%61/camp")]
    [DataRow("start https://a.net/%25%35%63")]
    [DataRow("start https://a.net/%")]
    [DataRow("start https://a.net/%2")]
    [DataRow("start https://a.net/%zz")]
    [DataRow("start https://a.net/&#92;/camp")]
    [DataRow("start https://a.net/&#x5c;/camp")]
    [DataRow("start https://a.net/&#0000000092;/camp")]
    [DataRow("start https://a.net/&quot;/camp")]
    [DataRow("start https://a.net/&amp;#92;/camp")]
    [DataRow("start https://a.net/&amp;quot;/camp")]
    [DataRow("start https://a.net/%26quot;/camp")]
    [DataRow("start https://a.net/%26%2392%3b/camp")]
    [DataRow("start https://a.net/&%2392;/camp")]
    [DataRow("start https://a.net/~&x")]
    [DataRow("start https://a.net/%7e%26x")]
    // The address is the one it shows: no user name and no encoded host.
    [DataRow("start https://bank.example%40evil.example/")]
    [DataRow("start https://bank.example@evil.example/")]
    [DataRow("start https://a%2enet/")]
    public void WhatHidesInABotsTellOrAddressIsBroken(string forged)
        => Assert.IsFalse(RunsACommand(PlayerText.Line("<a href='chatcmd:///" + forged + "'>x</a>", botMenus: true)), forged);

    /// <summary>
    /// Addresses put together at random from everything a client or a browser might decode: one that is kept never decodes,
    /// however often, to a backslash, a quote, markup, a line end or "~&amp;".
    /// </summary>
    [TestMethod]
    public void NoAddressThatIsKeptDecodesToACommand()
    {
        string[] parts =
        [
            "%", "%2", "%25", "5c", "5C", "0a", "%5c", "%0a", "%35", "%63", "%26", "%23", "%7e", "%3b", "%20", "&", "&amp;", "#", "92", "x5c", ";",
            "&#92;", "quot;", "amp;", "~", "a", "/", "=", "b1", "?"
        ];
        var random = new Random(20270101);
        int kept = 0;
        for (int i = 0; i < 300_000; i++)
        {
            var address = new StringBuilder("https://a.net/");
            for (int j = random.Next(1, 7); j > 0; j--)
                address.Append(parts[random.Next(parts.Length)]);
            string line = "<a href='chatcmd:///start " + address + "'>x</a>";
            if (PlayerText.Line(line, botMenus: true) != line)
                continue;
            kept++;
            // One pass of each, in either order, until nothing changes.
            foreach (bool percentFirst in new[] { true, false })
            {
                string text = address.ToString();
                for (int pass = 0; pass < 6; pass++)
                {
                    Assert.IsFalse(text.Contains("~&", StringComparison.Ordinal) || Regex.IsMatch(text, "[\\x00-\\x1f\\x7f\"'<>\\\\]"), address + " decodes to " + text);
                    text = percentFirst == (pass % 2 == 0) ? Uri.UnescapeDataString(text) : System.Net.WebUtility.HtmlDecode(text);
                }
            }
        }
        Assert.IsTrue(kept > 20_000, kept + " addresses were kept");
    }

    /// <summary>Bug #1332: the "tune in" links of a music bot's second window arrived as raw text.</summary>
    [TestMethod]
    public void OnlyABotsMenusMayOpenAWebPage()
    {
        const string Menu = "Playing: Bj\u00f6rk - <a href=\"text://<font color=#21F3A7>Last played songs</font>\">last played</a> - "
            + "<a href=\"text://Quality: <a href='chatcmd:///start https://stream.example.net:8000/radio/320?type=.mp3&x=1'>tune in</a>\">stream</a>";
        Assert.AreEqual(Menu, PlayerText.Line(Menu, botMenus: true));
        Assert.IsFalse(RunsACommand(PlayerText.Line(Menu)), "a player's own line opens nothing");
        foreach (string forged in new[]
        {
            "start file:///c:/x.exe", "start c:\\x.exe", "start \\\\host\\x.exe", "start javascript:x", "start x.exe https://a.net", "start https://", "start https:///c:/x.exe",
            "start https://a.net b", "start https://a.net\\n/camp", "start https://a.net\n/camp", "start https://a.net%0a/camp", "start https://a.net&#92;/camp",
            "start https://a.net~&!!!", "start https://bank.example@evil.example/", "start https://b\u00e4nk.net/", "start https://a.net/\u00a0/camp"
        })
            Assert.IsFalse(RunsACommand(PlayerText.Line("<a href='chatcmd:///" + forged + "'>x</a>", botMenus: true)), forged);
    }

    [TestMethod]
    public void RandomTextNeverKeepsACommandLink()
    {
        string[] parts = ["<", "a", "A", " ", "\t", "href", "=", "'", "\"", "\\", ">", "</a>", "text://", "chatcmd:///camp", "itemref://1/2/3", "lepins://v1z/a", "lepanel://v1z/a", "lepanel://open/a", "~&", "\u0001", "x"];
        var random = new Random(20261222);
        for (int i = 0; i < 200_000; i++)
        {
            var text = new StringBuilder();
            for (int j = random.Next(3, 16); j > 0; j--)
                text.Append(parts[random.Next(parts.Length)]);
            string clean = PlayerText.Line(text.ToString(), panels: true);
            Assert.IsFalse(RunsACommand(clean), text + " became " + clean);
        }
    }

    [TestMethod]
    public void OrganizationTextsCarryNoMarkup()
        => Assert.AreEqual("(a href='chatcmd:///camp')x(/a) ~ !", PlayerText.Plain("<a href='chatcmd:///camp'>x</a> ~&!"));

    /// <summary>
    /// Any anchor whose own tag, read as loosely as the client reads it, names a command outside a text window's value.
    /// The value of a window is looked into on its own: its anchors are found here as well.
    /// </summary>
    static bool RunsACommand(string text)
        => Regex.Matches(text, "<[\\s\\x00-\\x1f\\x7f-\\xff]*a(?=[^a-z])(?!\\s+href=(?:\"text://[^\"\\\\]*\"|'text://[^'\\\\]*')\\s*>)[^>]*", RegexOptions.IgnoreCase)
            .Any(m => m.Value.Contains("chatcmd", StringComparison.OrdinalIgnoreCase));
}
