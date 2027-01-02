namespace ZoneEngine_New.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Enums;
using AORebirth.Modules.Missions;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Modules;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;

using Vector3 = AORebirth.Core.Vector.Vector3;

using static PlayfieldPhaseRig;

/// <summary>Mission terminals in the phases of a split playfield: one terminal to the players, whichever phase they are in.</summary>
[TestClass]
public sealed class PlayfieldPhaseMissionTests
{
    const int EntrancePlayfield = 655;

    [DataTestMethod]
    [DataRow(1, 1)]
    [DataRow(2, 2)]
    [DataRow(2, 1)]
    [DataRow(1, 2)]
    public void A_mission_rolled_in_one_phase_can_be_accepted_in_any(int rollIn, int acceptIn)
    {
        using var w = new PlayfieldPhaseRig(new() { At = 4, Max = 2 });
        var hook = new Hook();
        ModuleMissionRolls rolls = Rolls(hook);
        Playfield from = w.Phase(rollIn), to = w.Phase(acceptIn);
        MissionTerminal terminal = Place(from);
        if (to != from)
            Place(to);
        Player player = w.Enter(1, from);
        PhaseSession session = w.SessionOf(player);

        OnTick(from, () => rolls.Roll(player, from, terminal, new QuestAlternativeMessage { MissionSliders = new() }, session));
        Assert.AreEqual(PlayfieldPhaseRig.Place, hook.Rolled!.PlayfieldId, "the module knows the place, not the phase");
        object batch = Offers(rolls, player) ?? throw new AssertFailedException("nothing offered\n" + string.Join("\n", w.Log.TakeLast(8)));
        int offer = ((System.Collections.IDictionary)batch).Keys.Cast<int>().Single();

        if (to != from)
            w.Move(to, player);
        OnTick(to, () => rolls.Accept(player, new Identity { Type = IdentityType.Mission, Instance = offer }, session));

        Assert.AreEqual(1, hook.Accepted.Count, "the terminal takes it");
        Assert.AreEqual(PlayfieldPhaseRig.Place, hook.Accepted[0].PlayfieldId);

        // EXPLOIT: an offer is used once, in whichever phase.
        OnTick(to, () => rolls.Accept(player, new Identity { Type = IdentityType.Mission, Instance = offer }, session));
        Assert.AreEqual(1, hook.Accepted.Count);
    }

    static MissionTerminal Place(Playfield playfield)
    {
        var template = new ItemTemplate { Id = 85302, Quality = 1 };
        template.Stats[CharacterStat.OriginatorType] = 1;
        var terminal = new MissionTerminal(new Identity { Type = (IdentityType)MissionTerminal.LiveIdentityType, Instance = 9 }, template)
        {
            Position = new Vector3(Quiet.x, Quiet.y, Quiet.z),
            Playfield = playfield
        };
        OnTick(playfield, () => playfield.GetRequiredService<DynelRegistry>().Register(terminal));
        return terminal;
    }

    /// <summary>
    /// The real service with one mission of its own: Missions.json of a development GameData may not load, and what the
    /// mission is made of does not matter here.
    /// </summary>
    static ModuleMissionRolls Rolls(Hook hook)
    {
        var logger = new StubLogger();
        var data = new GameDataStore(logger);
        DungeonLayoutGenerator layouts = Blank<DungeonLayoutGenerator>();
        var missions = new Dictionary<string, MissionDefinition> { ["Test"] = new() { Playfields = [EntrancePlayfield] } };
        object definitions = typeof(MissionDefinitions).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke([missions]);
        Type pair = typeof(DungeonLayoutGenerator).GetNestedType("Definitions", BindingFlags.NonPublic)!;
        Set(layouts, "_definitions", pair.GetConstructors().Single(c => c.GetParameters().Length == 2)
            .Invoke([DungeonPresets.Load(data, logger), definitions]));
        QuestDungeonService dungeons = Blank<QuestDungeonService>();
        Set(dungeons, "_layouts", layouts);
        Set(dungeons, "_entrances", new MissionDestinationSource(data.RootPath));
        ZoneModuleHost modules = Blank<ZoneModuleHost>();
        Set(modules, "_missionRollHook", hook);
        return new ModuleMissionRolls(modules, dungeons, Blank<QuestService>(), Blank<HashItemMinter>(), logger);
    }

    static object? Offers(ModuleMissionRolls rolls, Player player)
    {
        object states = Get(rolls, "_states")!;
        object?[] found = [player, null];
        if (!(bool)states.GetType().GetMethod("TryGetValue")!.Invoke(states, found)!)
            return null;
        object? batch = found[1]!.GetType().GetField("Batch")!.GetValue(found[1]);
        return batch?.GetType().GetProperty("Offers")!.GetValue(batch);
    }

    sealed class Hook : IMissionRollHook
    {
        internal MissionRollRequest? Rolled { get; private set; }
        internal List<MissionAcceptRequest> Accepted { get; } = new();

        public MissionRollResult Roll(MissionRollRequest request)
        {
            Rolled = request;
            return MissionRollResult.Of([new MissionOffer
            {
                Key = "one", Kind = MissionKind.FindItem, Title = "One", Quality = 10, LifetimeHours = 1,
                Dungeon = new MissionDungeon { Mission = "Test" }
            }]);
        }

        public MissionAcceptDecision Accept(MissionAcceptRequest request)
        {
            Accepted.Add(request);
            return MissionAcceptDecision.Handled();
        }
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static object? Get(object target, string field)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);

    static void Set(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
