namespace ZoneEngine_New.Core.Ai
{
    using GroveGames.BehaviourTree;
    using GroveGames.BehaviourTree.Nodes;
    using GroveGames.BehaviourTree.Nodes.Composites;
    using GroveGames.BehaviourTree.Nodes.Decorators;

    sealed class NpcBehaviourTree : BehaviourTree
    {
        readonly NpcBrain _brain;
        readonly NpcAiProfile _profile;

        public NpcBehaviourTree(IRoot root, NpcBrain brain, NpcAiProfile profile)
            : base(root)
        {
            _brain = brain;
            _profile = profile;
        }

        public override void SetupTree()
        {
            IParent root = Root.Selector("root");

            root.Conditional(_brain.ShouldLeash, "should-leash")
                .Sequence("leash")
                .Attach(new ReturnToSpawnNode(_brain))
                .Attach(new ResetNpcNode(_brain));

            // A program's walk that goes on in a fight (InFight) keeps the NPC off its target until the walk ends.
            IParent combat = root.Conditional(() => !_brain.ScriptWalksInFight && _brain.HasNearbyHate(), "has-nearby-hate")
                .Sequence("combat")
                .Attach(new SelectHighestThreatNode(_brain));

            IParent actions = combat.Selector("combat-actions");
            actions.Attach(_profile.CombatExtras);
            actions.Sequence("default-fight")
                .Attach(new MoveTowardTargetNode(_brain))
                .Attach(new StartFightingNode(_brain));

            // A player talking to the NPC: it stands until the chat closes. After leash and combat, before a patrol or
            // stroll. A program's walk (an escort) goes on: any player could otherwise stall it by talking to the NPC
            // (the Rookie Alien Hunter's S28 escort, team request 156).
            root.Conditional(() => _brain.IsHeldByConversation && !_brain.ScriptHoldsMovement, "in-conversation")
                .Attach(new HoldForConversationNode(_brain));
            // A program's walk: after leash and combat, so a fight preempts it as it preempts a patrol (unless InFight).
            root.Conditional(() => _brain.ScriptHoldsMovement, "scripted-move")
                .Attach(new ScriptedMoveNode(_brain));
            root.Conditional(() => _brain.PatrolEnabled, "patrol-enabled")
                .Attach(new PatrolNode(_brain));
            root.Conditional(() => _brain.WanderEnabled, "wander-enabled")
                .Attach(new WanderNode(_brain));
            root.Attach(new IdleNode(_brain));
        }
    }
}
