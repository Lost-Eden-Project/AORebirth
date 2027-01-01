namespace ZoneEngine_New.Tests;

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using AORebirth.Core.GameData;
using AORebirth.Modules.Missions;

using LostEden.Protocol.GameData;
using LostEden.Protocol.Messages.N3Messages;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using ZoneEngine_New.Core.Characters;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.GameData;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Modules;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;
using ZoneEngine_New.Core.Quests;
using ZoneEngine_New.Core.Quests.Dungeons;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>
/// Rubi-ka.org bug #1330: a roller in a team got team missions at an individual terminal. The mission module decides what
/// is offered, so the roll must tell it which kind of terminal was used.
/// </summary>
[TestClass]
public sealed class MissionTerminalKindTests
{
    [DataTestMethod]
    [DataRow(1, MissionTerminalKind.Individual)]
    [DataRow(2, MissionTerminalKind.Team)]
    [DataRow(3, MissionTerminalKind.Individual)]
    [DataRow(4, MissionTerminalKind.Team)]
    [DataRow(5, MissionTerminalKind.Individual)]
    [DataRow(6, MissionTerminalKind.Team)]
    [DataRow(0, MissionTerminalKind.Unknown)]
    public void TheRollNamesTheTerminalsKind(int originatorType, MissionTerminalKind kind)
    {
        var template = new ItemTemplate { Id = 85302, Quality = 1 };
        template.Stats[CharacterStat.OriginatorType] = originatorType;
        var terminal = new MissionTerminal(new Identity { Type = (IdentityType)MissionTerminal.LiveIdentityType, Instance = 9 }, template)
        {
            Position = new Vector3(1, 0, 1)
        };
        var hook = new Hook();
        Playfield playfield = Blank<Playfield>();
        Set(playfield, "<Identity>k__BackingField", new Identity { Type = IdentityType.Playfield2, Instance = 655 });
        ZoneModuleHost modules = Blank<ZoneModuleHost>();
        Set(modules, "_missionRollHook", hook);
        var rolls = new ModuleMissionRolls(modules, Blank<QuestDungeonService>(), Blank<QuestService>(), Blank<HashItemMinter>(), new StubLogger());
        Player player = TestWorld.CreatePlayer(1);
        var session = new RecordingZoneSession { State = SessionState.InPlay };

        rolls.Roll(player, playfield, terminal, new QuestAlternativeMessage { MissionSliders = new() }, session);

        Assert.AreEqual(kind, hook.Asked!.TerminalKind);
        Assert.AreEqual(9, hook.Asked.Terminal.Instance);
    }

    /// <summary>Every terminal in the world that rolls missions says which kind it is; only the training booths do not.</summary>
    [TestMethod]
    public void EveryPlacedTerminalIsWhatItsNameSays()
    {
        string? root = Environment.GetEnvironmentVariable(GameDataPaths.EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(root) || !File.Exists(Path.Combine(root, GameDataPaths.ItemsFileName)))
            Assert.Inconclusive("Set AO_REBIRTH_GAMEDATA_PATH to the private GameData.");
        var catalog = new ItemTemplateCatalog(new GameDataStore(new StubLogger()), new StubLogger());
        ItemTemplate[] terminals = catalog.Templates.Where(t => t.Name?.EndsWith("Mission Terminal", StringComparison.Ordinal) == true
            && t.DynelType == (int)IdentityType.MissionTerminal).ToArray();

        Assert.IsTrue(terminals.Length >= 12, terminals.Length + " mission terminals");
        foreach (ItemTemplate template in terminals)
        {
            var terminal = new MissionTerminal(new Identity { Type = IdentityType.MissionTerminal, Instance = 1 }, template);
            Assert.AreEqual(template.Name!.Contains("Individual") ? MissionTerminalKind.Individual : MissionTerminalKind.Team,
                terminal.Kind, template.Id + " " + template.Name);
        }
    }

    sealed class Hook : IMissionRollHook
    {
        internal MissionRollRequest? Asked { get; private set; }

        public MissionRollResult Roll(MissionRollRequest request)
        {
            Asked = request;
            return MissionRollResult.Refuse("no");
        }

        public MissionAcceptDecision Accept(MissionAcceptRequest request) => MissionAcceptDecision.Refuse("no");
    }

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    static void Set(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
