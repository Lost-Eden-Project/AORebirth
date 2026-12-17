namespace AORebirth.Enums
{
    using System;

    /// <summary>
    /// Nano-program bits stored on <c>ItemTemplate.Flags</c>. Same integer as item flags,
    /// different meaning when the template is a nano.
    /// </summary>
    [Flags]
    public enum NanoFlags : int
    {
        None = 0,
        NoResistCannotFumble = 1 << 1,
        BreakOnAttack = 1 << 3,
        BreakOnSpellAttack = 1 << 5,
        BreakOnDebuff = 1 << 7,
        Interruptable = BreakOnAttack | BreakOnSpellAttack | BreakOnDebuff,
        NoRemoveNoNCUFriendly = 1 << 8,

        /// <summary>
        /// Both bits (0x200 | 0x2000) on an <see cref="IsBuff"/> nano: it ends when its owner changes playfield.
        /// </summary>
        RemoveOnZone = (1 << 9) | (1 << 13),
        NotRemovable = 1 << 14,
        IsHostile = 1 << 15,
        IsBuff = 1 << 16,
        NoTimerNotify = 1 << 19,

        /// <summary>
        /// On an NPC the NCU entry does not run out at its TimeExist: it lasts until the NPC dies, then ends and runs its
        /// OnTerminate. The Pyramid of Home's 3 s spawn nanos (Sleeping Nightmare 302828 on a Vortex Soldier brings its
        /// Energy Vortex) ran 22-1050 s, each until its NPC's death (live capture 2026-12-13, team request #171).
        /// </summary>
        LastsUntilNpcDeath = 1 << 20,
        DontRemoveOnDeath = 1 << 21,
        CannotRefresh = 1 << 23,
        WantCollision = 1 << 31,
    }
}
