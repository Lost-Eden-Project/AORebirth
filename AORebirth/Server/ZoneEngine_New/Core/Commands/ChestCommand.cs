namespace ZoneEngine_New.Core.Commands
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;

    using AORebirth.Enums;

    using LostEden.Protocol.GameData;

    using ZoneEngine_New.Core.Data;
    using ZoneEngine_New.Core.Entities;
    using ZoneEngine_New.Core.GameData;
    using ZoneEngine_New.Core.Inventory;
    using ZoneEngine_New.Core.Mobs;
    using ZoneEngine_New.Core.Playfield;
    using ZoneEngine_New.Core.Playfield.Locality;
    using ZoneEngine_New.Core.Quests;
    using ZoneEngine_New.Core.Quests.Dungeons;

    /// <summary>
    /// <c>.chest</c>: a chest's loot table and loot roll simulation, for the selected chest (the table and quality its
    /// contents rolled from) or for a Dungeons/Chests.json preset at a given quality.
    /// </summary>
    public sealed class ChestCommand : IGmCommand
    {
        /// <summary>Upper bound for one roll simulation.</summary>
        const int MaxLootRolls = 10000;

        readonly HashItemMinter _minter;
        readonly DungeonLayoutGenerator _dungeons;
        readonly LootTableReport _report;
        readonly IItemTemplateCatalog _items;

        public ChestCommand(IGameData gameData, IItemTemplateCatalog items, HashItemMinter minter, DungeonLayoutGenerator dungeons)
        {
            ArgumentNullException.ThrowIfNull(dungeons);
            _minter = minter ?? throw new ArgumentNullException(nameof(minter));
            _dungeons = dungeons;
            _report = new LootTableReport(gameData, items, minter);
            _items = items ?? throw new ArgumentNullException(nameof(items));
        }

        public string Name => "chest";

        public int RequiredGmLevel => 1;

        public string Usage => ".chest loot [roll [count]] | presets | preset <name> [roll <ql> [count] [chest template]] | spawn <chest template> [<preset> <ql>]";

        public GmCommandHelp Help { get; } = new(
            "Chest loot: the selected chest's loot table, or a Dungeons/Chests.json preset's, and simulated rolls of it.",
            [
                new(".chest loot", "The selected chest's loot table, the quality it rolled at and every item each row can drop."),
                new(".chest loot roll [count]", "Rolls the selected chest's table count times (default 1, at most " + MaxLootRolls.ToString(CultureInfo.InvariantCulture) + ") as its contents were rolled."),
                new(".chest presets", "The Chests.json presets and how many loot rows each has."),
                new(".chest preset <name>", "That preset's loot tables: LootTable and each chest kind's LootByTemplate table."),
                new(".chest spawn <chest template>", "An empty chest drawn as that item template where you stand (a Shadow Rift: 162451-162454, 162630-162632). Opening it runs the template's OnOpen; emptied, it despawns as any opened chest."),
                new(".chest spawn <chest template> <preset> <ql>", "The same chest filled from that Chests.json preset's table for the template (else its LootTable), rolled at quality ql as a mission chest of that quality."),
                new(".chest preset <name> roll <ql> [count] [chest template]", "Rolls each of that preset's tables (or only the table a chest drawn as that template rolls) count times at quality ql, as a mission chest of that quality rolls."),
            ],
            [
                new(".chest loot roll 1000", "A thousand rolls of the chest you have selected."),
                new(".chest preset rk roll 100 500", "Five hundred QL 100 rolls of each rk table."),
                new(".chest preset rk roll 83 1000 23163", "A thousand QL 83 rolls of what an rk Barrel holds."),
            ],
            "A mission chest keeps the table its mission froze at acceptance; a preset reads the current Chests.json (after a Dungeons GameData reload).");

        public void Execute(GmCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            string[] args = context.Args;
            if (args.Length == 0)
            {
                context.SendUsage();
                return;
            }

            switch (args[0].ToLowerInvariant())
            {
                case "loot":
                    TargetLoot(context, args);
                    return;
                case "presets" when args.Length == 1:
                    Presets(context);
                    return;
                case "preset" when args.Length >= 2:
                    PresetLoot(context, args);
                    return;
                case "spawn" when args.Length is 2 or 4:
                    Spawn(context, args);
                    return;
                default:
                    context.SendUsage();
                    return;
            }
        }

        /// <summary>
        /// <c>.chest spawn &lt;template&gt; [&lt;preset&gt; &lt;ql&gt;]</c>: a chest drawn as the item template, at the GM's position
        /// and facing; empty, or filled from the preset's table for that template rolled at ql.
        /// </summary>
        void Spawn(GmCommandContext context, string[] args)
        {
            string text = args[1];
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int template) || template <= 0)
            {
                context.SendUsage("The chest template is an item template id.");
                return;
            }
            if (!_items.TryGet(template, out _))
            {
                GmCommandFeedback.Send(context.Session, context.Player, "No item template " + template.ToString(CultureInfo.InvariantCulture) + ".");
                return;
            }
            List<MobItemTableEntry>? loot = null;
            int quality = 0;
            if (args.Length == 4)
            {
                if (!int.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out quality)
                    || quality is < 1 or > QuestDungeonTemplate.MaxMissionQuality)
                {
                    context.SendUsage("Usage: .chest spawn <chest template> <preset> <ql 1-" + QuestDungeonTemplate.MaxMissionQuality.ToString(CultureInfo.InvariantCulture) + ">");
                    return;
                }
                if (_dungeons.Presets is not DungeonPresets presets)
                {
                    GmCommandFeedback.Send(context.Session, context.Player, "The dungeon presets are not loaded.");
                    return;
                }
                DungeonChestBlock? block = presets.ResolveChests(args[2], out string? problem);
                if (block == null)
                {
                    GmCommandFeedback.Send(context.Session, context.Player, problem ?? "No chest preset " + args[2] + ".");
                    return;
                }
                loot = block.LootFor(template);
            }

            Player gm = context.Player;
            if (gm.Playfield is not { } playfield)
                return;

            var chest = new Chest(new Identity { Type = IdentityType.Container, Instance = playfield.GetRequiredService<IItemInstanceIdAllocator>().Allocate() })
            {
                Playfield = playfield,
                Position = gm.Position,
                Rotation = gm.Rotation,
                SpawnSource = SpawnSource.Command,
                SpawnDefinition = ChestSpawnDefinition.MissionChest(template),
                RolledTable = loot,
                RolledQuality = quality,
                RolledFrom = ".chest spawn"
            };
            // Filled as a mission chest is: the table rolled once at the quality, the items in memory until taken.
            if (loot != null)
            {
                var rolled = new List<(int LowId, int HighId, int Quality)>();
                LootableDynel.RollItemTable(loot, quality, _minter, Chest.LootCapacity, 0, rolled);
                for (int slot = 0; slot < rolled.Count; slot++)
                {
                    (int lowId, int highId, int ql) = rolled[slot];
                    if (!chest.Loot.Add(slot, _minter.CreateWithNewInstance(lowId, highId, ql, ItemSource.Loot)))
                        break;
                }
            }
            if (!playfield.GetRequiredService<DynelRegistry>().TryRegister(chest))
            {
                GmCommandFeedback.Send(context.Session, context.Player, "The chest could not be placed.");
                return;
            }
            playfield.GetRequiredService<PlayfieldLocality>().RegisterDynel(chest);
            GmCommandFeedback.Send(context.Session, context.Player,
                "Chest " + template.ToString(CultureInfo.InvariantCulture) + " placed where you stand"
                + (loot == null ? ", empty" : ", " + chest.Loot.Content.Count.ToString(CultureInfo.InvariantCulture) + " items")
                + "; step back to see it.");
        }

        void TargetLoot(GmCommandContext context, string[] args)
        {
            int rolls = 0;
            if (args.Length >= 2)
            {
                if (!string.Equals(args[1], "roll", StringComparison.OrdinalIgnoreCase) || args.Length > 3)
                {
                    context.SendUsage();
                    return;
                }
                rolls = 1;
                if (args.Length == 3 && !TryParseRolls(context, args[2], out rolls))
                    return;
            }

            if (!TryResolveChest(context, out Chest chest))
                return;
            if (chest.RolledTable == null)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "This chest was not filled from a loot table.");
                return;
            }

            string name = "Chest " + chest.Identity.Instance.ToString(CultureInfo.InvariantCulture);
            string source = string.Format(
                CultureInfo.InvariantCulture, "{0}, QL {1}", chest.RolledFrom ?? "chest", chest.RolledQuality);
            Send(context, rolls == 0
                ? Table(name + " loot", source, chest.RolledTable)
                : Roll(name, source, chest.RolledTable, chest.RolledQuality, rolls));
        }

        void Presets(GmCommandContext context)
        {
            if (_dungeons.Presets is not DungeonPresets presets)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "The dungeon presets are not loaded.");
                return;
            }

            var rows = new List<string>();
            foreach (string name in presets.ChestPresetNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                DungeonChestBlock? block = presets.ResolveChests(name, out string? problem);
                rows.Add(block == null
                    ? name + "  (" + problem + ")"
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}  {1}  {2} loot rows{3}{4}",
                        name,
                        block.Enabled == true ? "enabled" : "disabled",
                        block.LootTable?.Count ?? 0,
                        block.LootByTemplate is { Count: > 0 } kinds
                            ? string.Format(CultureInfo.InvariantCulture, ", {0} chest kinds with their own", kinds.Count)
                            : string.Empty,
                        block.SitePool == true ? "  site pool" : string.Empty));
            }

            Send(context, LootTableReport.Links(rows, string.Format(CultureInfo.InvariantCulture, "Chest presets ({0})", rows.Count)));
        }

        void PresetLoot(GmCommandContext context, string[] args)
        {
            // preset <name> | preset <name> roll <ql> [count]
            int rolls = 0;
            int quality = 0;
            int? onlyTemplate = null;
            if (args.Length > 2)
            {
                if (!string.Equals(args[2], "roll", StringComparison.OrdinalIgnoreCase) || args.Length is < 4 or > 6
                    || !int.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out quality)
                    || quality is < 1 or > QuestDungeonTemplate.MaxMissionQuality)
                {
                    context.SendUsage("Usage: .chest preset <name> roll <ql 1-" + QuestDungeonTemplate.MaxMissionQuality.ToString(CultureInfo.InvariantCulture) + "> [count] [chest template]");
                    return;
                }
                rolls = 1;
                if (args.Length >= 5 && !TryParseRolls(context, args[4], out rolls))
                    return;
                if (args.Length == 6)
                {
                    if (!int.TryParse(args[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int template) || template <= 0)
                    {
                        context.SendUsage("Usage: .chest preset <name> roll <ql> [count] [chest template id]");
                        return;
                    }
                    onlyTemplate = template;
                }
            }

            if (_dungeons.Presets is not DungeonPresets presets)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "The dungeon presets are not loaded.");
                return;
            }

            string name = args[1];
            DungeonChestBlock? block = presets.ResolveChests(name, out string? problem);
            if (block == null)
            {
                GmCommandFeedback.Send(context.Session, context.Player, problem + ". .chest presets lists them.");
                return;
            }

            // The block's tables: one per listed chest kind, then LootTable for every other chest.
            var tables = new List<(string Label, IReadOnlyList<MobItemTableEntry> Rows)>();
            if (onlyTemplate is int only)
                tables.Add((KindLabel(only), block.LootFor(only)));
            else
            {
                foreach ((int kind, List<MobItemTableEntry>? rows) in (block.LootByTemplate ?? []).OrderBy(k => k.Key))
                    tables.Add((KindLabel(kind), rows ?? []));
                tables.Add((block.LootByTemplate is { Count: > 0 } ? "any other chest" : "every chest", block.LootTable ?? []));
            }

            var lines = new List<string>();
            foreach ((string label, IReadOnlyList<MobItemTableEntry> rows) in tables)
                lines.AddRange(rolls == 0
                    ? Table("Chests." + name + " " + label, block.Enabled == true ? "enabled" : "disabled", rows)
                    : Roll("Chests." + name + " " + label, string.Format(CultureInfo.InvariantCulture, "QL {0}", quality), rows, quality, rolls));
            Send(context, lines);
        }

        /// <summary>A chest kind by its template id and the item's name (Barrel 23163).</summary>
        string KindLabel(int template)
            => _report.ItemName(template) + " " + template.ToString(CultureInfo.InvariantCulture);

        IReadOnlyList<string> Table(string title, string detail, IReadOnlyList<MobItemTableEntry> table)
        {
            var rows = new List<string> { LootTableReport.Heading(title, detail) };
            if (table.Count == 0)
                rows.Add("(no loot rows: the chests spawn empty)");
            int items = _report.AppendTableRows(rows, table);
            return LootTableReport.Links(rows, string.Format(CultureInfo.InvariantCulture, "{0} ({1} items)", title, items));
        }

        /// <summary>The table rolled <paramref name="rolls"/> times exactly as a chest's contents are: at the quality, no variance, the chest's capacity.</summary>
        IReadOnlyList<string> Roll(string name, string detail, IReadOnlyList<MobItemTableEntry> table, int quality, int rolls)
        {
            var drops = new Dictionary<(int LowId, int HighId, int Quality), int>();
            var rolled = new List<(int LowId, int HighId, int Quality)>();
            int empty = 0;
            int total = 0;
            for (int roll = 0; roll < rolls; roll++)
            {
                rolled.Clear();
                LootableDynel.RollItemTable(table, quality, _minter, Chest.LootCapacity, 0, rolled);
                if (rolled.Count == 0)
                    empty++;
                total += rolled.Count;
                foreach ((int LowId, int HighId, int Quality) item in rolled)
                    drops[item] = drops.GetValueOrDefault(item) + 1;
            }

            string heading = LootTableReport.Heading(name, string.Format(
                CultureInfo.InvariantCulture, "{0}, {1} {2}", detail, rolls, rolls == 1 ? "roll" : "rolls"));
            string title = string.Format(CultureInfo.InvariantCulture, "{0} loot roll x{1}", name, rolls);
            return _report.RollLinks(title, heading, "chest", rolls, empty, total, drops);
        }

        static bool TryParseRolls(GmCommandContext context, string text, out int rolls)
        {
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out rolls) && rolls is >= 1 and <= MaxLootRolls)
                return true;
            GmCommandFeedback.Send(context.Session, context.Player, "Roll count must be 1-" + MaxLootRolls.ToString(CultureInfo.InvariantCulture) + ".");
            return false;
        }

        static bool TryResolveChest(GmCommandContext context, out Chest chest)
        {
            chest = null!;
            Playfield? playfield = context.Player.Playfield;
            if (playfield == null)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "Not on a playfield.");
                return false;
            }

            if (context.Player.Target == Identity.None)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "No target. Select a chest first.");
                return false;
            }

            DynelRegistry registry = playfield.GetRequiredService<DynelRegistry>();
            if (!registry.TryGet(context.Player.Target, out Dynel? dynel) || dynel is not Chest target)
            {
                GmCommandFeedback.Send(context.Session, context.Player, "Target is not a chest.");
                return false;
            }

            chest = target;
            return true;
        }

        static void Send(GmCommandContext context, IReadOnlyList<string> lines)
            => GmCommandFeedback.SendLines(context.Session, context.Player, lines);
    }
}
