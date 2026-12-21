namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.Playfield;

    /// <summary>
    /// <c>.online</c>: every player online, grouped by real profession (not VisualProfession), highest level first.
    /// Open to everyone, so each caller is held to a short cooldown. A caller who may use .tp gets a [TP] link beside
    /// every other named player that says <c>.tp to &lt;name&gt;</c>. <c>.online playfield</c> (staff with
    /// <see cref="PlayfieldPermission"/>) lists everyone, hidden characters included, grouped by the playfield they are in.
    /// </summary>
    public sealed class OnlineCommand : IGmCommand
    {
        static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(5);

        /// <summary>The permission that runs <c>.online playfield</c>.</summary>
        public const string PlayfieldPermission = "online.playfield";

        readonly Lazy<PlayfieldManager> _playfields;
        readonly ZoneEngine_New.Core.World.WorldLink? _world;
        readonly ConcurrentDictionary<int, DateTime> _lastUseUtc = new();

        public OnlineCommand(Lazy<PlayfieldManager> playfields, ZoneEngine_New.Core.World.WorldLink? world = null)
        {
            ArgumentNullException.ThrowIfNull(playfields);
            _playfields = playfields;
            _world = world;
        }

        internal sealed record Entry(string Name, bool Teleportable, int Level, int Profession, int PlayfieldId = 0);

        public string Name => "online";

        public string Usage => ".online [playfield]";

        public GmCommandHelp Help { get; } = new(
            "Lists every player online, grouped by profession, highest level first.",
            [
                new(".online", "The online list."),
                new(".online playfield", "Staff: everyone online, hidden characters included, grouped by playfield name."),
            ],
            [
                new(".online", "Who is on."),
                new(".online playfield", "Who is where."),
            ],
            "Open to everyone, with a short cooldown. Callers who may use .tp get a [TP] link beside each player. "
            + "The playfield list needs the " + PlayfieldPermission + " permission.");

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            bool byPlayfield = false;
            if (context.Args.Length > 0)
            {
                if (context.Args.Length > 1 || !string.Equals(context.Args[0], "playfield", StringComparison.OrdinalIgnoreCase))
                {
                    context.SendUsage();
                    return;
                }

                if (!context.Require(PlayfieldPermission))
                    return;
                byPlayfield = true;
            }

            DateTime nowUtc = DateTime.UtcNow;
            int callerId = context.Player.Identity.Instance;
            if (_lastUseUtc.TryGetValue(callerId, out DateTime lastUtc) && nowUtc - lastUtc < Cooldown)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "Please wait a moment before using .online again.");
                return;
            }

            _lastUseUtc[callerId] = nowUtc;
            // Teleport links only for those who can use them.
            bool canTeleport = context.Has(TeleportCommand.Permission);

            // Characters hidden with .visibility off are left off the list for players; GMs still see them.
            bool showHidden = byPlayfield || context.Player.IsGm;

            if (_world != null)
            {
                // Every zone instance: World's directory. The reply is sent from the caller's own tick.
                Player caller = context.Player;
                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    List<Entry> online;
                    try
                    {
                        AORebirth.World.Contracts.V1.ListOnlineReply reply = await _world.ListOnlineAsync().ConfigureAwait(false);
                        // A character still entering holds a session with only its id; its name, level and
                        // profession arrive once it has loaded, so it is left off until then.
                        online = reply.Characters
                            .Where(character => !string.IsNullOrEmpty(character.Name))
                            .Where(character => showHidden || !Player.IsHiddenCharacter(character.CharacterId))
                            .Select(character => new Entry(
                            character.Name,
                            canTeleport && character.CharacterId != callerId,
                            character.Level,
                            character.Profession,
                            character.PlayfieldId)).ToList();
                    }
                    catch (Exception)
                    {
                        online = LocalEntries(canTeleport, callerId, showHidden);
                    }

                    // Playfield names are read off the tick, here.
                    IReadOnlyList<string> pages = Build(online, byPlayfield);
                    caller.Playfield?.DispatchPlayerProjection(caller,
                        () => GmCommandFeedback.SendLines(context.Session, context.Player, pages));
                });
                return;
            }

            GmCommandFeedback.SendLines(context.Session, context.Player, Build(LocalEntries(canTeleport, callerId, showHidden), byPlayfield));
        }

        List<Entry> LocalEntries(bool canTeleport, int callerId, bool showHidden)
            => _playfields.Value.SnapshotPlayers()
                .Where(player => !string.IsNullOrEmpty(player.Name))
                .Where(player => showHidden || !player.HiddenFromPlayers)
                .Select(player => new Entry(
                    player.Name!,
                    canTeleport && player.Identity.Instance != callerId,
                    player.Stats.GetOrZero(CharacterStat.Level),
                    player.Stats.GetOrZero(CharacterStat.Profession),
                    player.Playfield?.Identity.Instance ?? 0))
                .ToList();

        static IReadOnlyList<string> Build(List<Entry> entries, bool byPlayfield)
        {
            string title = string.Format(CultureInfo.InvariantCulture, "Players Online ({0})", entries.Count);
            return byPlayfield
                ? PlayfieldPages(title, entries, ZoneEngine_New.Core.WorldSimulation.DestinationsCatalog.Instance.PlayfieldName)
                : Pages(title, entries);
        }

        /// <summary>
        /// The <c>.online playfield</c> popup link(s): one block per playfield, ordered by name, its players highest level
        /// first with their profession. <paramref name="playfieldName"/> names a playfield id, null when it has no name.
        /// </summary>
        internal static IReadOnlyList<string> PlayfieldPages(string title, IReadOnlyList<Entry> entries, Func<int, string?> playfieldName)
        {
            ArgumentNullException.ThrowIfNull(playfieldName);
            var blocks = new List<string>();
            foreach (var group in entries
                .GroupBy(entry => entry.PlayfieldId)
                .Select(group => (Heading: PlayfieldHeading(group.Key, playfieldName), Players: group))
                .OrderBy(group => group.Heading, StringComparer.OrdinalIgnoreCase))
            {
                var block = new System.Text.StringBuilder();
                block.Append(DiagAoml.Section(DiagAoml.Safe(group.Heading)))
                    .Append(' ')
                    .Append(DiagAoml.Muted("(" + group.Players.Count().ToString(CultureInfo.InvariantCulture) + ")"));

                foreach (var entry in group.Players
                    .OrderByDescending(entry => entry.Level)
                    .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
                {
                    block.Append("<br>")
                        .Append(DiagAoml.Indent)
                        .Append(DiagAoml.Name(DiagAoml.Safe(entry.Name)))
                        .Append("&#160;&#160;")
                        .Append(DiagAoml.Label("Lvl"))
                        .Append(' ')
                        .Append(DiagAoml.Color(LevelColor(entry.Level), entry.Level.ToString(CultureInfo.InvariantCulture)))
                        .Append("&#160;&#160;")
                        .Append(DiagAoml.Muted(ProfessionName(entry.Profession)));
                    if (entry.Teleportable)
                        block.Append("&#160;&#160;").Append(DiagAoml.Link(".tp to " + DiagAoml.Safe(entry.Name), "[TP]"));
                }

                blocks.Add(block.ToString());
            }

            return DiagAoml.Pages(title, header: null, blocks);
        }

        /// <summary><c>Omni-1 Trade (565)</c>; <c>Playfield 6012</c> when it has no name; <c>Unknown playfield</c> for 0.</summary>
        static string PlayfieldHeading(int playfieldId, Func<int, string?> playfieldName)
        {
            if (playfieldId <= 0)
                return "Unknown playfield";

            string id = playfieldId.ToString(CultureInfo.InvariantCulture);
            string? name = playfieldName(playfieldId);
            return string.IsNullOrWhiteSpace(name) ? "Playfield " + id : name + " (" + id + ")";
        }

        /// <summary>The popup link(s) for <paramref name="entries"/>: grouped by profession, highest level first.</summary>
        internal static IReadOnlyList<string> Pages(string title, IReadOnlyList<Entry> entries)
        {
            // One block per profession so a page break never separates a heading from its players.
            var blocks = new List<string>();
            foreach (var group in entries
                .GroupBy(entry => entry.Profession)
                .OrderBy(group => ProfessionName(group.Key), StringComparer.Ordinal))
            {
                var block = new System.Text.StringBuilder();
                block.Append(DiagAoml.Section(ProfessionName(group.Key)))
                    .Append(' ')
                    .Append(DiagAoml.Muted("(" + group.Count().ToString(CultureInfo.InvariantCulture) + ")"));

                foreach (var entry in group
                    .OrderByDescending(entry => entry.Level)
                    .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
                {
                    block.Append("<br>")
                        .Append(DiagAoml.Indent)
                        .Append(DiagAoml.Name(DiagAoml.Safe(entry.Name)))
                        .Append("&#160;&#160;")
                        .Append(DiagAoml.Label("Lvl"))
                        .Append(' ')
                        .Append(DiagAoml.Color(LevelColor(entry.Level), entry.Level.ToString(CultureInfo.InvariantCulture)));
                    if (entry.Teleportable)
                        block.Append("&#160;&#160;").Append(DiagAoml.Link(".tp to " + DiagAoml.Safe(entry.Name), "[TP]"));
                }

                blocks.Add(block.ToString());
            }

            return DiagAoml.Pages(title, header: null, blocks);
        }

        /// <summary>Level tiers at a glance: grey under 50, green under 100, cyan under 150, yellow under 200, orange 200+.</summary>
        static string LevelColor(int level) => level switch
        {
            >= 200 => DiagAoml.Orange,
            >= 150 => DiagAoml.Yellow,
            >= 100 => DiagAoml.Cyan,
            >= 50 => DiagAoml.Green,
            _ => DiagAoml.Grey
        };

        static string ProfessionName(int profession)
        {
            if (profession <= 0 || !Enum.IsDefined(typeof(Profession), (uint)profession))
                return string.Format(CultureInfo.InvariantCulture, "Unknown ({0})", profession);

            string raw = ((Profession)profession).ToString();
            var spaced = new System.Text.StringBuilder(raw.Length + 4);
            for (int i = 0; i < raw.Length; i++)
            {
                if (i > 0 && char.IsUpper(raw[i]))
                    spaced.Append(' ');
                spaced.Append(raw[i]);
            }

            return spaced.ToString();
        }
    }
}
