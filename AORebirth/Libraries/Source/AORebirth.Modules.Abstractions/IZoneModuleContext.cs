namespace AORebirth.Modules
{
    using AORebirth.Modules.Content;
    using AORebirth.Modules.Events;
    using AORebirth.Modules.Network;
    using AORebirth.Modules.World;

    /// <summary>What the host offers a module during <see cref="IZoneModule.Initialize"/>.</summary>
    public interface IZoneModuleContext
    {
        /// <summary>The module id from its module.json.</summary>
        string ModuleId { get; }

        /// <summary>The module's own folder (Modules/&lt;Id&gt;).</summary>
        string ModuleDirectory { get; }

        IModuleLogger Log { get; }

        /// <summary>Gameplay events. Handlers run synchronously on the playfield's tick thread.</summary>
        IZoneEvents Events { get; }

        /// <summary>The zone's Knubot dialog scripts: check, reload, and where overrides go (module API 1.1).</summary>
        IKnubotScripts Knubot { get; }

        /// <summary>Read-only snapshots of this zone instance's players and NPCs (module API 1.2).</summary>
        IZoneWorld World { get; }

        /// <summary>Messages and NPC refreshes, run on the owning playfield tick (module API 1.2).</summary>
        IZoneActions Actions { get; }

        /// <summary>Reloadable GameData and the override folder it is read through (module API 1.3).</summary>
        IZoneGameData GameData { get; }

        /// <summary>The clock every module timestamp is on (module API 1.6).</summary>
        IZoneClock Clock { get; }

        /// <summary>
        /// The module's own database tables (module API 1.14). Reading it needs nothing; opening a connection needs the
        /// <c>database</c> capability. A host older than 1.14 throws <see cref="System.NotSupportedException"/>.
        /// </summary>
        Data.IModuleDatabase Database => throw new System.NotSupportedException("The module database needs a module API 1.14 host.");

        /// <summary>
        /// The GM role definitions, the commands and the permissions they can grant (module API 1.25). A host older than 1.25
        /// throws <see cref="System.NotSupportedException"/>.
        /// </summary>
        Staff.IStaffRoles StaffRoles => throw new System.NotSupportedException("The GM roles need a module API 1.25 host.");

        /// <summary>
        /// The Notum Wars tower sites, their Control Towers and their timers (module API 1.27). A host older than 1.27 throws
        /// <see cref="System.NotSupportedException"/>.
        /// </summary>
        ITowerSites TowerSites => throw new System.NotSupportedException("The tower sites need a module API 1.27 host.");

        /// <summary>
        /// Whether this zone instance is the primary one (module API 1.19): the one World gives the world-wide jobs. While
        /// a zone swap runs two instances side by side, only the primary should hold anything there is one of: fixed
        /// listener ports, files only one process may write, timers that act on the whole world. It turns true shortly
        /// after startup on a world with one zone, and moves from the old instance to the new one during a swap. A host
        /// older than 1.19 always says true. A module that follows it sets <c>"PrimaryAware": true</c> in module.json.
        /// </summary>
        bool IsPrimary => true;

        /// <summary>
        /// Raised with the new value when <see cref="IsPrimary"/> changes (module API 1.19), on a background thread, not a
        /// playfield tick. Release what the primary holds when it turns false; take it when it turns true.
        /// </summary>
        event System.Action<bool> PrimaryChanged
        {
            add { }
            remove { }
        }

        /// <summary>
        /// Reads Modules/&lt;Id&gt;/config.json (case-insensitive, comments allowed), or returns null when it is absent.
        /// </summary>
        T? GetConfig<T>() where T : class;

        /// <summary>
        /// Installs the byte filter every new zone connection goes through. Only one module may register one; a second
        /// registration fails module startup.
        /// </summary>
        void RegisterConnectionFilter(IConnectionFilterProvider provider);

        /// <summary>
        /// Adds a GM command (module API 1.2). Only during <see cref="IZoneModule.Initialize"/>. A name that a built-in
        /// command or another module already uses fails this module's startup (the zone's, when the module is Required).
        /// </summary>
        void RegisterGmCommand(Commands.ModuleGmCommand command);

        /// <summary>
        /// Installs the hook that decides on login handoffs to this zone (module API 1.4). Only during
        /// <see cref="IZoneModule.Initialize"/>, and only one module may register one; a second registration fails that
        /// module's startup.
        /// </summary>
        void RegisterHandoffHook(IHandoffHook hook);

        /// <summary>
        /// Adds an observer for the N3 messages <paramref name="subscription"/> names (module API 1.5). Only during
        /// <see cref="IZoneModule.Initialize"/>; several modules may each register several. Needs <c>observe-messages</c>.
        /// </summary>
        void RegisterMessageObserver(IMessageObserver observer, MessageSubscription subscription);

        /// <summary>
        /// Adds an observer told when a client is told an entity exists and when it stops (module API 1.6). Only during
        /// <see cref="IZoneModule.Initialize"/>; several modules may each register several. Needs <c>observe-visibility</c>.
        /// </summary>
        void RegisterVisibilityObserver(IVisibilityObserver observer, VisibilitySubscription subscription);

        /// <summary>
        /// Installs the hook that rolls mission terminal offers and decides what accepting one gives (module API 1.10).
        /// Only during <see cref="IZoneModule.Initialize"/>, and only one module may register one; a second registration
        /// fails that module's startup. Needs <c>roll-missions</c>.
        /// </summary>
        void RegisterMissionRollHook(Missions.IMissionRollHook hook);

        /// <summary>
        /// Handles inbound N3 messages of <paramref name="messageType"/>, a type the engine has no reader for (module API
        /// 1.12). Only during <see cref="IZoneModule.Initialize"/>; one handler per type; needs the <c>handle-messages</c>
        /// capability. Throws for a type the engine reads itself or another module already handles.
        /// </summary>
        void RegisterMessageHandler(int messageType, IModuleMessageHandler handler);

        /// <summary>
        /// Makes the module's own data reloadable while the zone runs (module API 1.13), listed and reloaded as
        /// <c>&lt;module id&gt;/&lt;Name&gt;</c> beside the GameData catalogs (<see cref="IZoneGameData.Reloadable"/>).
        /// Only during <see cref="IZoneModule.Initialize"/>; needs no capability (reloading it, from another module,
        /// needs <c>gamedata-reload</c>). Throws for an invalid name or one the module already registered.
        /// </summary>
        void RegisterReloadable(IModuleReloadable reloadable);
    }
}
