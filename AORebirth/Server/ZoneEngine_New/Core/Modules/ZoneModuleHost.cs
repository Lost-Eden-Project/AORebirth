namespace ZoneEngine_New.Core.Modules
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Reflection;
    using System.Security.Cryptography;
    using System.Text.Json;

    using AORebirth.Modules;
    using AORebirth.Modules.Commands;
    using AORebirth.Modules.Content;
    using AORebirth.Modules.Events;
    using AORebirth.Modules.Missions;
    using AORebirth.Modules.Network;
    using AORebirth.Modules.World;

    using ZoneEngine_New.Core.Logging;

    /// <summary>
    /// Loads the external modules named in Config/Modules.json once at startup, each into its own load context, and
    /// holds what they registered. With no Modules.json nothing is loaded and every hook point is a no-op.
    /// Modules are trusted code running in the zone process. With Modules.json HotReload enabled, a module that opts in
    /// (module.json SupportsHotReload) can be unloaded and loaded again while the zone runs (ZoneModuleHost.HotReload.cs).
    /// </summary>
    public sealed partial class ZoneModuleHost
    {
        private static readonly int ApiMajorVersion = typeof(IZoneModule).Assembly.GetName().Version?.Major ?? 0;

        private readonly IZoneLogger _logger;
        private readonly IKnubotScripts _knubot;
        private readonly IZoneGameData _gameData;
        private readonly List<LoadedModule> _modules = new();
        private readonly ZoneModuleActions _actions;
        private readonly ModuleMessageObservers _messages;
        private readonly ModuleMessageHandlers _messageHandlers;
        private readonly ModuleReloadables _reloadables;
        private readonly string? _databaseConnection;
        private readonly ModuleStaffRoles _staffRoles;
        private readonly ModuleTowerSites _towerSites;
        private Dictionary<string, List<string>> _capabilities = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string ModuleId, ModuleGmCommand Command)> _gmCommands = new();
        private readonly HashSet<string> _required = new(StringComparer.OrdinalIgnoreCase);
        private string? _initializing;
        private IConnectionFilterProvider? _connectionFilter;
        private string? _connectionFilterOwner;
        private IHandoffHook? _handoffHook;
        private string? _handoffHookOwner;
        private IMissionRollHook? _missionRollHook;
        private string? _missionRollHookOwner;

        private ZoneModuleHost(IZoneLogger logger, IKnubotScripts knubot, IZoneGameData gameData,
            Func<Playfield.PlayfieldManager> playfields, Func<ZoneEngine_New.Core.Accounts.AccountSanctionService>? accounts,
            string? gameDataRoot, Func<ZoneEngine_New.Core.Lifecycle.ShutdownScheduler>? shutdown,
            ModuleReloadables reloadables, string? databaseConnection, ModuleStaffRoles staffRoles, ModuleTowerSites towerSites)
        {
            _towerSites = towerSites;
            _staffRoles = staffRoles;
            _logger = logger;
            _playfields = playfields;
            _knubot = knubot;
            _gameData = gameData;
            _reloadables = reloadables;
            _databaseConnection = databaseConnection;
            Events = new ZoneModuleEvents(logger);
            World = new ZoneModuleWorld(playfields);
            _actions = new ZoneModuleActions(playfields, accounts, gameDataRoot, logger, shutdown);
            _messages = new ModuleMessageObservers(logger);
            _messageHandlers = new ModuleMessageHandlers(logger);
        }

        public ZoneModuleEvents Events { get; }

        private volatile bool _primary;

        /// <summary>Whether this instance holds World's duty (module API 1.19 IsPrimary); false until World says so.</summary>
        public bool IsPrimary => _primary;

        /// <summary>World gave this instance the duty or took it away: tell the modules that follow it.</summary>
        public void SetPrimary(bool primary)
        {
            if (_primary == primary)
                return;
            _primary = primary;
            _logger.Info("Modules: this instance is " + (primary ? "now" : "no longer") + " primary.");
            Events.PrimaryChanged.Raise(primary);
        }

        /// <summary>The world view every playfield tick publishes into while a module reads it.</summary>
        internal ZoneModuleWorld World { get; }

        public int Count => _modules.Count;

        /// <summary>The message observers for new connections, or null when no module observes messages.</summary>
        public ModuleMessageObservers? MessageObservers => _messages.HasInbound || _messages.HasOutbound ? _messages : null;

        /// <summary>The N3 types modules handle (module API 1.12); null when none does.</summary>
        public ModuleMessageHandlers? MessageHandlers => _messageHandlers.Count != 0 ? _messageHandlers : null;

        public static ZoneModuleHost Load(
            string gameDataRoot,
            IZoneLogger logger,
            Func<Knubot.KnubotCatalog> knubot,
            Func<Playfield.PlayfieldManager> playfields,
            Func<ZoneEngine_New.Core.GameData.GameDataReloadRegistry>? gameData = null,
            Func<ZoneEngine_New.Core.Accounts.AccountSanctionService>? accounts = null,
            Func<ZoneEngine_New.Core.Lifecycle.ShutdownScheduler>? shutdown = null,
            ModuleReloadables? reloadables = null,
            string? databaseConnection = null,
            Func<ZoneEngine_New.Core.Accounts.AccountRoleService>? roles = null,
            Func<ZoneEngine_New.Core.Commands.GmCommandDispatcher>? commands = null,
            Func<ZoneEngine_New.Core.LandControl.LandControlService>? landControl = null)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(knubot);
            ArgumentNullException.ThrowIfNull(playfields);
            reloadables ??= new ModuleReloadables();
            var host = new ZoneModuleHost(logger, new ModuleKnubotScripts(knubot),
                new ModuleGameData(gameData ?? (() => new ZoneEngine_New.Core.GameData.GameDataReloadRegistry([], reloadables))),
                playfields, accounts, gameDataRoot, shutdown, reloadables, databaseConnection,
                new ModuleStaffRoles(roles, commands), new ModuleTowerSites(landControl));
            string? settingsPath = ModulesSettings.ResolvePath(gameDataRoot);
            if (settingsPath == null)
            {
                logger.Info("Modules: no " + ModulesSettings.ConfigFileName + "; no modules loaded.");
                return host;
            }

            ModulesSettings settings = ModulesSettings.Load(settingsPath);
            string modulesDirectory = settings.ResolveModulesDirectory(settingsPath);
            host._modulesDirectory = modulesDirectory;
            host._hotReload = settings.HotReload ?? new HotReloadSettings();
            if (host._hotReload.Enabled)
                host.PrepareStaging();
            HashSet<string> required = host._required;
            required.UnionWith(settings.Required);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            host._capabilities = host.LoadCapabilities(settings, logger, host._actions.Operations.Select(x => x.Name));
            logger.Info($"Modules: config={settingsPath} directory={modulesDirectory} enabled={settings.Enabled.Count}");

            foreach (string id in settings.Enabled)
            {
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    continue;

                try
                {
                    string moduleDirectory = Path.GetFullPath(Path.Combine(modulesDirectory, id));
                    host._modules.Add(host.LoadModule(id, moduleDirectory, moduleDirectory, generation: 0));
                }
                catch (Exception exception)
                {
                    host.Forget(id);
                    logger.Error(exception, "Module " + id + " failed to load.");
                    if (required.Contains(id))
                        throw new InvalidOperationException("Required module " + id + " failed to load.", exception);
                }
            }

            return host;
        }

        /// <summary>The registered connection filter for a new zone connection, or null when no module filters traffic.</summary>
        public IConnectionFilter? CreateConnectionFilter(Guid sessionId, EndPoint? remoteEndPoint)
        {
            IConnectionFilterProvider? provider = _connectionFilter;
            return provider?.Create(new ConnectionInfo(sessionId, remoteEndPoint));
        }

        /// <summary>Whether a module registered a handoff hook.</summary>
        public bool HasHandoffHook => _handoffHook != null;

        /// <summary>The module that registered the handoff hook, or null.</summary>
        public string? HandoffHookOwner => _handoffHookOwner;

        /// <summary>The module's decision, or admit when there is no hook. A hook that throws refuses the handoff.</summary>
        public HandoffDecision DecideHandoff(HandoffRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            IHandoffHook? hook = _handoffHook;
            if (hook == null)
                return HandoffDecision.Admit();

            try
            {
                return hook.Decide(request);
            }
            catch (Exception exception)
            {
                // A broken hook must not let clients past whatever it was guarding.
                _logger.Error(exception, "Module " + _handoffHookOwner + " handoff hook failed; refusing the handoff.");
                return HandoffDecision.Refuse("hook failed");
            }
        }

        /// <summary>The registered mission roll hook, or null when terminals are out of service.</summary>
        internal IMissionRollHook? MissionRollHook => _missionRollHook;

        /// <summary>The module that registered the mission roll hook, or null.</summary>
        internal string? MissionRollHookOwner => _missionRollHookOwner;

        /// <summary>
        /// The module GM commands, checked against the built-in names when the GM command dispatcher is built (before the
        /// zone accepts connections). A module whose command clashes is shut down and unloaded, as if it had failed to
        /// load; when it is Required, zone startup fails.
        /// </summary>
        internal IReadOnlyList<(string ModuleId, ModuleGmCommand Command)> BindGmCommands(IEnumerable<string> builtInNames)
        {
            var builtIns = new HashSet<string>(builtInNames, StringComparer.OrdinalIgnoreCase);
            foreach (string moduleId in _gmCommands.Where(x => builtIns.Contains(x.Command.Name)).Select(x => x.ModuleId)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
            {
                string names = string.Join(", ", _gmCommands
                    .Where(x => string.Equals(x.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase) && builtIns.Contains(x.Command.Name))
                    .Select(x => "." + x.Command.Name));
                var failure = new InvalidOperationException("Module " + moduleId + " GM command clashes with a built-in: " + names);
                _logger.Error(failure, "Module " + moduleId + " failed to start; unloading it.");
                int index = _modules.FindIndex(x => string.Equals(x.Id, moduleId, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    ShutdownModule(_modules[index]);
                    _modules.RemoveAt(index);
                }

                Forget(moduleId);
                if (_required.Contains(moduleId))
                    throw new InvalidOperationException("Required module " + moduleId + " failed to start.", failure);
            }

            foreach ((string moduleId, ModuleGmCommand command) in _gmCommands)
                _logger.Info(string.Format(CultureInfo.InvariantCulture, "Module {0} GM command .{1} permission={2}",
                    moduleId, command.Name, AORebirth.Core.Security.StaffPermission.ForCommand(command.Name)));
            return _gmCommands.ToArray();
        }

        /// <summary>Drops everything <paramref name="moduleId"/> registered.</summary>
        private void Forget(string moduleId)
        {
            Events.RemoveModule(moduleId);
            _messages.RemoveModule(moduleId);
            _messageHandlers.RemoveModule(moduleId);
            _reloadables.RemoveModule(moduleId);
            _gmCommands.RemoveAll(x => string.Equals(x.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));
            if (string.Equals(_connectionFilterOwner, moduleId, StringComparison.OrdinalIgnoreCase))
            {
                _connectionFilter = null;
                _connectionFilterOwner = null;
            }

            if (string.Equals(_handoffHookOwner, moduleId, StringComparison.OrdinalIgnoreCase))
            {
                _handoffHook = null;
                _handoffHookOwner = null;
            }

            if (string.Equals(_missionRollHookOwner, moduleId, StringComparison.OrdinalIgnoreCase))
            {
                _missionRollHook = null;
                _missionRollHookOwner = null;
            }
        }

        private void ShutdownModule(LoadedModule module)
        {
            try
            {
                foreach (IZoneModule entry in module.Entries)
                    entry.Shutdown();
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Module " + module.Id + " failed to shut down.");
            }
        }

        public void Shutdown()
        {
            _shuttingDown = true;
            // A hot reload under way finishes first, so it cannot put a module back after this.
            bool gated = _reloadGate.Wait(TimeSpan.FromSeconds(30));
            try
            {
                lock (_sync)
                {
                    for (int i = _modules.Count - 1; i >= 0; i--)
                        ShutdownModule(_modules[i]);

                    _modules.Clear();
                }
            }
            finally
            {
                if (gated)
                    _reloadGate.Release();
            }
        }

        /// <summary>Reads module.json from <paramref name="sourceDirectory"/> and checks the assembly it names.</summary>
        private static (ModuleManifest Manifest, string AssemblyPath) ReadManifest(string id, string sourceDirectory)
        {
            string manifestPath = Path.Combine(sourceDirectory, ModuleManifest.FileName);
            if (!File.Exists(manifestPath))
                throw new FileNotFoundException("Module manifest not found.", manifestPath);

            ModuleManifest manifest;
            using (FileStream stream = File.OpenRead(manifestPath))
                manifest = JsonSerializer.Deserialize<ModuleManifest>(stream, ModulesSettings.JsonOptions)
                    ?? throw new InvalidDataException("Empty module manifest: " + manifestPath);
            if (!string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Module manifest id '{manifest.Id}' does not match enabled id '{id}'.");
            if (string.IsNullOrWhiteSpace(manifest.Assembly))
                throw new InvalidDataException("Module manifest names no assembly: " + manifestPath);

            string assemblyPath = Path.GetFullPath(Path.Combine(sourceDirectory, manifest.Assembly));
            if (!assemblyPath.StartsWith(sourceDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Module assembly must be inside the module folder: " + manifest.Assembly);
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException("Module assembly not found.", assemblyPath);
            return (manifest, assemblyPath);
        }

        /// <summary>
        /// Loads and initializes one module. <paramref name="moduleDirectory"/> is the module's own folder (its config and
        /// data, IZoneModuleContext.ModuleDirectory); <paramref name="sourceDirectory"/> holds the code to load, the same
        /// folder except for a hot reload from elsewhere. A hot-reloadable module runs a staged copy of that code in a
        /// collectible context, so the files on disk can be replaced while it runs.
        /// </summary>
        private LoadedModule LoadModule(string id, string moduleDirectory, string sourceDirectory, int generation)
        {
            (ModuleManifest manifest, string assemblyPath) = ReadManifest(id, sourceDirectory);
            // Without a private staging folder the module loads for good, as with hot reload off.
            bool collectible = _hotReload.Enabled && manifest.SupportsHotReload && _stagingRoot != null;
            string? stagedDirectory = null;
            string loadPath = assemblyPath;
            if (collectible)
            {
                stagedDirectory = Stage(manifest.Id, sourceDirectory, generation);
                loadPath = Path.Combine(stagedDirectory, Path.GetRelativePath(sourceDirectory, assemblyPath));
            }

            var context = new ModuleLoadContext(id, loadPath, collectible);
            bool loaded = false;
            try
            {
                Assembly assembly = context.LoadFromAssemblyPath(loadPath);
                CheckApiVersion(assembly);

                Type[] entryTypes = assembly.GetExportedTypes()
                    .Where(type => type.IsClass && !type.IsAbstract && typeof(IZoneModule).IsAssignableFrom(type))
                    .ToArray();
                if (entryTypes.Length == 0)
                    throw new InvalidDataException("Module assembly has no public IZoneModule: " + assemblyPath);

                _capabilities.TryGetValue(manifest.Id, out List<string>? granted);
                var gate = new CapabilityGate(manifest.Id, granted, _logger);
                CheckOperations(manifest, gate);
                ModuleDatabase.RequireCurrent(manifest.Id, sourceDirectory, gate, _databaseConnection);
                var moduleContext = new ZoneModuleContext(this, manifest.Id, moduleDirectory, gate);
                var entries = new List<IZoneModule>(entryTypes.Length);
                _initializing = manifest.Id;
                try
                {
                    foreach (Type type in entryTypes)
                    {
                        var entry = (IZoneModule)(Activator.CreateInstance(type)
                            ?? throw new InvalidOperationException("Could not create " + type.FullName));
                        entry.Initialize(moduleContext);
                        entries.Add(entry);
                    }
                }
                catch
                {
                    // Whatever already started stops again, so a failed (re)load leaves nothing running.
                    foreach (IZoneModule started in entries)
                    {
                        try { started.Shutdown(); }
                        catch (Exception exception) { _logger.Error(exception, "Module " + manifest.Id + " failed to shut down."); }
                    }

                    gate.Revoke();
                    throw;
                }
                finally
                {
                    _initializing = null;
                }

                string sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath)));
                var module = new LoadedModule(manifest.Id, entries)
                {
                    Version = string.IsNullOrWhiteSpace(manifest.Version) ? "?" : manifest.Version,
                    Sha256 = sha256,
                    Context = collectible ? context : null,
                    Gate = gate,
                    Generation = generation,
                    SourceDirectory = sourceDirectory,
                    StagedDirectory = stagedDirectory
                };
                _logger.Info(string.Format(CultureInfo.InvariantCulture,
                    "Module loaded id={0} version={1} assembly={2} sha256={3} entries={4} connectionFilter={5} handoffHook={6} missionRolls={7} hotReload={8} generation={9}",
                    manifest.Id,
                    module.Version,
                    Path.GetFileName(assemblyPath),
                    sha256,
                    entries.Count,
                    string.Equals(_connectionFilterOwner, manifest.Id, StringComparison.OrdinalIgnoreCase) ? "yes" : "no",
                    string.Equals(_handoffHookOwner, manifest.Id, StringComparison.OrdinalIgnoreCase) ? "yes" : "no",
                    string.Equals(_missionRollHookOwner, manifest.Id, StringComparison.OrdinalIgnoreCase) ? "yes" : "no",
                    collectible ? "yes" : "no",
                    generation));
                loaded = true;
                return module;
            }
            finally
            {
                // A module that failed to load leaves nothing behind to collect.
                if (!loaded && collectible)
                    context.Unload();
            }
        }

        private static void CheckApiVersion(Assembly assembly)
        {
            AssemblyName? api = assembly.GetReferencedAssemblies().FirstOrDefault(reference =>
                string.Equals(reference.Name, ModuleLoadContext.SharedAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (api == null)
                throw new InvalidDataException("Module does not reference " + ModuleLoadContext.SharedAssemblyName + ".");
            if ((api.Version?.Major ?? -1) != ApiMajorVersion)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                    "Module was built against module API {0}; this engine provides {1}.", api.Version, ApiMajorVersion));
        }

        /// <summary>
        /// The operations module.json says the module needs (module API 1.5) must exist on this engine and be granted, or
        /// the module does not load.
        /// </summary>
        private void CheckOperations(ModuleManifest manifest, CapabilityGate gate)
        {
            var offered = new HashSet<string>(_actions.Operations.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            foreach (string operation in manifest.Operations ?? new List<string>())
            {
                if (!offered.Contains(operation))
                    throw new InvalidDataException("Module needs operation '" + operation + "', which this engine does not offer.");
                if (!gate.AllowsOperation(operation))
                    throw new InvalidDataException("Module needs operation '" + operation
                        + "', which Config/Modules.json Capabilities does not grant it.");
            }

            // The capabilities module.json says the module cannot work without (module API 1.14).
            foreach (string capability in manifest.Capabilities ?? new List<string>())
            {
                if (!_knownCapabilities.Contains(capability))
                    throw new InvalidDataException("Module needs capability '" + capability + "', which this engine does not know.");
                if (!gate.Allows(capability))
                    throw new InvalidDataException("Module needs capability '" + capability
                        + "', which Config/Modules.json Capabilities does not grant it.");
            }
        }

        // The capability names of this engine: the fixed ones below and every operation name.
        private readonly HashSet<string> _knownCapabilities = new(StringComparer.OrdinalIgnoreCase);

        private Dictionary<string, List<string>> LoadCapabilities(ModulesSettings settings, IZoneLogger logger,
            IEnumerable<string> operations)
        {
            HashSet<string> known = _knownCapabilities;
            known.UnionWith(new[]
            {
                ModuleCapabilities.ReadWorld, ModuleCapabilities.RefreshNpc, ModuleCapabilities.SendMessages,
                ModuleCapabilities.GameDataReload, ModuleCapabilities.RespawnNpc, ModuleCapabilities.ObserveMessages,
                ModuleCapabilities.ReadSessions, ModuleCapabilities.ObserveActions, ModuleCapabilities.ObserveVisibility,
                ModuleCapabilities.ObserveChat, ModuleCapabilities.ReadChatText, ModuleCapabilities.ReadSanctions,
                ModuleCapabilities.RollMissions, ModuleCapabilities.HandleMessages, ModuleCapabilities.SendRawMessages,
                ModuleCapabilities.Database, ModuleCapabilities.ReadGmRoles, ModuleCapabilities.ManageGmRoles,
                ModuleCapabilities.ReadTowerSites
            });
            known.UnionWith(operations);
            var capabilities = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach ((string id, List<string>? names) in settings.Capabilities ?? new Dictionary<string, List<string>>())
            {
                var granted = new List<string>();
                foreach (string name in names ?? new List<string>())
                {
                    if (known.Contains(name))
                        granted.Add(name);
                    else
                        logger.Warn("Modules: unknown capability '" + name + "' for module " + id + " ignored.");
                }

                capabilities[id] = granted;
                logger.Info("Modules: " + id + " capabilities=" + (granted.Count == 0 ? "none" : string.Join(",", granted)));
            }

            return capabilities;
        }

        private void RegisterGmCommand(string moduleId, ModuleGmCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            ArgumentNullException.ThrowIfNull(command.Execute);
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("GM commands can only be registered during Initialize.");
            string name = command.Name ?? string.Empty;
            if (name.Length == 0 || name.Length > 32 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new ArgumentException("A GM command name is 1-32 letters, digits, '-' or '_', without the dot: '" + name + "'.");
            if (command.RequiredGmLevel < 0)
                throw new ArgumentException("RequiredGmLevel cannot be negative for ." + name + ".");
            foreach (string permission in (command.Permissions ?? throw new ArgumentException("Permissions cannot be null for ." + name + ".")).Keys)
            {
                if (!AORebirth.Core.Security.StaffPermission.IsValid(permission, allowPattern: false))
                    throw new ArgumentException("." + name + " declares '" + permission + "', which is not lower-case words joined by dots.");
            }

            (string ModuleId, ModuleGmCommand Command) owner = _gmCommands.FirstOrDefault(x =>
                string.Equals(x.Command.Name, name, StringComparison.OrdinalIgnoreCase));
            if (owner.Command != null)
                throw new InvalidOperationException("GM command ." + name + " is already registered by module " + owner.ModuleId + ".");
            _gmCommands.Add((moduleId, command));
        }

        private void RegisterConnectionFilter(string moduleId, IConnectionFilterProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            // Sessions keep the filter they were given: one that appears or changes mid-run would split them.
            if (_reloading)
                throw new InvalidOperationException("A connection filter cannot be registered by a hot reload; restart the zone.");
            if (_connectionFilter != null)
                throw new InvalidOperationException(
                    "Module " + _connectionFilterOwner + " already registered the connection filter; only one is allowed.");
            _connectionFilter = provider;
            _connectionFilterOwner = moduleId;
        }

        private void RegisterMessageObserver(string moduleId, IMessageObserver observer, MessageSubscription subscription)
        {
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Message observers can only be registered during Initialize.");
            _messages.Add(moduleId, observer, subscription);
        }

        private void RegisterVisibilityObserver(string moduleId, IVisibilityObserver observer, VisibilitySubscription subscription)
        {
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Visibility observers can only be registered during Initialize.");
            Events.Visibility.Add(moduleId, observer, subscription);
        }

        private void RegisterHandoffHook(string moduleId, IHandoffHook hook)
        {
            ArgumentNullException.ThrowIfNull(hook);
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A handoff hook can only be registered during Initialize.");
            // World learns at registration whether this zone has a handoff hook.
            if (_reloading)
                throw new InvalidOperationException("A handoff hook cannot be registered by a hot reload; restart the zone.");
            if (_handoffHook != null)
                throw new InvalidOperationException(
                    "Module " + _handoffHookOwner + " already registered the handoff hook; only one is allowed.");
            _handoffHook = hook;
            _handoffHookOwner = moduleId;
        }

        private void RegisterMessageHandler(string moduleId, int messageType, IModuleMessageHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Message handlers can only be registered during Initialize.");
            // The engine's own readers come first: a module cannot take over a message the engine handles.
            if (Enum.IsDefined(typeof(LostEden.Protocol.Messages.N3MessageType), messageType))
                throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "Message type 0x{0:x8} ({1}) is read by the engine; a module may only handle a type the engine does not.",
                    messageType, (LostEden.Protocol.Messages.N3MessageType)messageType));
            _messageHandlers.Add(moduleId, messageType, handler);
        }

        private void RegisterMissionRollHook(string moduleId, IMissionRollHook hook)
        {
            ArgumentNullException.ThrowIfNull(hook);
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A mission roll hook can only be registered during Initialize.");
            if (_missionRollHook != null)
                throw new InvalidOperationException(
                    "Module " + _missionRollHookOwner + " already registered the mission roll hook; only one is allowed.");
            _missionRollHook = hook;
            _missionRollHookOwner = moduleId;
        }

        private void RegisterReloadable(string moduleId, IModuleReloadable reloadable)
        {
            ArgumentNullException.ThrowIfNull(reloadable);
            if (!string.Equals(_initializing, moduleId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Reloadables can only be registered during Initialize.");
            _reloadables.Add(moduleId, reloadable);
            _logger.Info("Module " + moduleId + " reloadable " + moduleId + ModuleReloadables.Separator + reloadable.Name
                + " files=" + string.Join(",", reloadable.Files ?? []));
        }

        private sealed class LoadedModule(string id, List<IZoneModule> entries)
        {
            public string Id { get; } = id;

            public List<IZoneModule> Entries { get; } = entries;

            public string Version { get; init; } = "?";

            public string Sha256 { get; init; } = string.Empty;

            /// <summary>The collectible context of a hot-reloadable module; null for one loaded for good.</summary>
            public ModuleLoadContext? Context { get; set; }

            public CapabilityGate? Gate { get; init; }

            public int Generation { get; init; }

            public string SourceDirectory { get; init; } = string.Empty;

            public string? StagedDirectory { get; init; }
        }

        private sealed class ZoneModuleContext : IZoneModuleContext
        {
            private readonly ZoneModuleHost _host;
            private readonly CapabilityGate _gate;

            // Its own options and resolver, so the metadata cached for the module's config types goes when the module is
            // unloaded: options with equal settings share one process-wide metadata cache, and a resolver of their own
            // makes these unequal to every other.
            private readonly JsonSerializerOptions _configJson = new(ModulesSettings.JsonOptions)
            {
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            };

            public ZoneModuleContext(ZoneModuleHost host, string moduleId, string moduleDirectory, CapabilityGate gate)
            {
                _host = host;
                _gate = gate;
                ModuleId = moduleId;
                ModuleDirectory = moduleDirectory;
                Log = new ModuleLogger(host._logger, moduleId);
                Events = new ModuleEventsView(host.Events, moduleId, gate);
                Knubot = host._knubot;
                World = new GatedWorld(host.World, gate);
                Actions = new GatedActions(host._actions, gate);
                GameData = new GatedGameData(host._gameData, gate);
                Database = new ModuleDatabase(moduleId, gate, host._databaseConnection);
                StaffRoles = new GatedStaffRoles(host._staffRoles, gate);
                TowerSites = new GatedTowerSites(host._towerSites, gate);
            }

            public AORebirth.Modules.Staff.IStaffRoles StaffRoles { get; }

            public ITowerSites TowerSites { get; }

            public AORebirth.Modules.Data.IModuleDatabase Database { get; }

            public bool IsPrimary => _host.IsPrimary;

            public event Action<bool> PrimaryChanged
            {
                add { _gate.ThrowIfRevoked(); _host.Events.PrimaryChanged.Add(ModuleId, value); }
                remove => _host.Events.PrimaryChanged.Remove(ModuleId, value);
            }

            public IZoneWorld World { get; }

            public IZoneGameData GameData { get; }

            public IZoneActions Actions { get; }

            public string ModuleId { get; }

            public string ModuleDirectory { get; }

            public IModuleLogger Log { get; }

            public IZoneEvents Events { get; }

            public IKnubotScripts Knubot { get; }

            public IZoneClock Clock => ModuleClock.Instance;

            public T? GetConfig<T>() where T : class
            {
                string path = Path.Combine(ModuleDirectory, "config.json");
                if (!File.Exists(path))
                    return null;
                using FileStream stream = File.OpenRead(path);
                return JsonSerializer.Deserialize<T>(stream, _configJson);
            }

            public void RegisterConnectionFilter(IConnectionFilterProvider provider)
                => _host.RegisterConnectionFilter(ModuleId, provider);

            public void RegisterGmCommand(ModuleGmCommand command) => _host.RegisterGmCommand(ModuleId, command);

            public void RegisterHandoffHook(IHandoffHook hook) => _host.RegisterHandoffHook(ModuleId, hook);

            public void RegisterMessageObserver(IMessageObserver observer, MessageSubscription subscription)
            {
                _gate.Require(ModuleCapabilities.ObserveMessages);
                _host.RegisterMessageObserver(ModuleId, observer, subscription);
            }

            public void RegisterVisibilityObserver(IVisibilityObserver observer, VisibilitySubscription subscription)
            {
                _gate.Require(ModuleCapabilities.ObserveVisibility);
                _host.RegisterVisibilityObserver(ModuleId, observer, subscription);
            }

            public void RegisterMissionRollHook(IMissionRollHook hook)
            {
                _gate.Require(ModuleCapabilities.RollMissions);
                _host.RegisterMissionRollHook(ModuleId, hook);
            }

            public void RegisterMessageHandler(int messageType, IModuleMessageHandler handler)
            {
                _gate.Require(ModuleCapabilities.HandleMessages);
                _host.RegisterMessageHandler(ModuleId, messageType, handler);
            }

            public void RegisterReloadable(IModuleReloadable reloadable) => _host.RegisterReloadable(ModuleId, reloadable);
        }

        private sealed class ModuleEventsView : IZoneEvents
        {
            private readonly ZoneModuleEvents _events;
            private readonly string _moduleId;
            private readonly CapabilityGate _gate;

            // A module without read-chat-text gets its PlayerSpoke handler wrapped so the text is stripped; the wrapper is
            // kept to unsubscribe it.
            private readonly Dictionary<Action<PlayerSpokeEvent>, Action<PlayerSpokeEvent>> _chatWrappers = new();

            public ModuleEventsView(ZoneModuleEvents events, string moduleId, CapabilityGate gate)
            {
                _events = events;
                _moduleId = moduleId;
                _gate = gate;
            }

            public event Action<PlayerActionEvent> PlayerActionAttempted
            {
                add { _gate.Require(ModuleCapabilities.ObserveActions); _events.PlayerActionAttempted.Add(_moduleId, value); }
                remove => _events.PlayerActionAttempted.Remove(_moduleId, value);
            }

            public event Action<PlayerActionEvent> PlayerActionResolved
            {
                add { _gate.Require(ModuleCapabilities.ObserveActions); _events.PlayerActionResolved.Add(_moduleId, value); }
                remove => _events.PlayerActionResolved.Remove(_moduleId, value);
            }

            public event Action<CooldownEvent> CooldownStarted
            {
                add { _gate.Require(ModuleCapabilities.ObserveActions); _events.CooldownStarted.Add(_moduleId, value); }
                remove => _events.CooldownStarted.Remove(_moduleId, value);
            }

            public event Action<CooldownEvent> CooldownEnded
            {
                add { _gate.Require(ModuleCapabilities.ObserveActions); _events.CooldownEnded.Add(_moduleId, value); }
                remove => _events.CooldownEnded.Remove(_moduleId, value);
            }

            public event Action<PlayerMovementCorrectedEvent> PlayerMovementCorrected
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerMovementCorrected.Add(_moduleId, value); }
                remove => _events.PlayerMovementCorrected.Remove(_moduleId, value);
            }

            public event Action<ItemMovedEvent> ItemMoved
            {
                add { _gate.ThrowIfRevoked(); _events.ItemMoved.Add(_moduleId, value); }
                remove => _events.ItemMoved.Remove(_moduleId, value);
            }

            public event Action<PlayerSpokeEvent> PlayerSpoke
            {
                add
                {
                    ArgumentNullException.ThrowIfNull(value);
                    _gate.Require(ModuleCapabilities.ObserveChat);
                    if (_gate.Allows(ModuleCapabilities.ReadChatText))
                    {
                        _events.PlayerSpoke.Add(_moduleId, value);
                        return;
                    }

                    Action<PlayerSpokeEvent> withoutText = spoke => value(new PlayerSpokeEvent
                    {
                        CharacterId = spoke.CharacterId,
                        PlayfieldId = spoke.PlayfieldId,
                        Timestamp = spoke.Timestamp,
                        RequestTimestamp = spoke.RequestTimestamp,
                        Channel = spoke.Channel,
                        Length = spoke.Length
                    });
                    lock (_chatWrappers)
                        _chatWrappers[value] = withoutText;
                    _events.PlayerSpoke.Add(_moduleId, withoutText);
                }
                remove
                {
                    lock (_chatWrappers)
                    {
                        if (_chatWrappers.Remove(value, out Action<PlayerSpokeEvent>? wrapper))
                        {
                            _events.PlayerSpoke.Remove(_moduleId, wrapper);
                            return;
                        }
                    }

                    _events.PlayerSpoke.Remove(_moduleId, value);
                }
            }

            public event Action<CombatResolvedEvent> CombatResolved
            {
                add { _gate.ThrowIfRevoked(); _events.CombatResolved.Add(_moduleId, value); }
                remove => _events.CombatResolved.Remove(_moduleId, value);
            }

            public event Action<HealthResolvedEvent> HealthResolved
            {
                add { _gate.ThrowIfRevoked(); _events.HealthResolved.Add(_moduleId, value); }
                remove => _events.HealthResolved.Remove(_moduleId, value);
            }

            public event Action<AbsorbSpentEvent> AbsorbSpent
            {
                add { _gate.ThrowIfRevoked(); _events.AbsorbSpent.Add(_moduleId, value); }
                remove => _events.AbsorbSpent.Remove(_moduleId, value);
            }

            public event Action<PlayerPlayfieldEvent> PlayerLeaving
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerLeaving.Add(_moduleId, value); }
                remove => _events.PlayerLeaving.Remove(_moduleId, value);
            }

            public event Action<PlayfieldPulseEvent> PlayfieldPulse
            {
                add { _gate.ThrowIfRevoked(); _events.PlayfieldPulse.Add(_moduleId, value); }
                remove => _events.PlayfieldPulse.Remove(_moduleId, value);
            }

            public event Action<NpcKilledEvent> NpcKilled
            {
                add { _gate.ThrowIfRevoked(); _events.NpcKilled.Add(_moduleId, value); }
                remove => _events.NpcKilled.Remove(_moduleId, value);
            }

            public event Action<PlayerDiedEvent> PlayerDied
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerDied.Add(_moduleId, value); }
                remove => _events.PlayerDied.Remove(_moduleId, value);
            }

            public event Action<PlayerPlayfieldEvent> PlayerEnteredPlayfield
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerEnteredPlayfield.Add(_moduleId, value); }
                remove => _events.PlayerEnteredPlayfield.Remove(_moduleId, value);
            }

            public event Action<PlayerPlayfieldEvent> PlayerLeftPlayfield
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerLeftPlayfield.Add(_moduleId, value); }
                remove => _events.PlayerLeftPlayfield.Remove(_moduleId, value);
            }

            public event Action<PlayerSessionEvent> PlayerLoggedIn
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerLoggedIn.Add(_moduleId, value); }
                remove => _events.PlayerLoggedIn.Remove(_moduleId, value);
            }

            public event Action<PlayerSessionEvent> PlayerLoggedOut
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerLoggedOut.Add(_moduleId, value); }
                remove => _events.PlayerLoggedOut.Remove(_moduleId, value);
            }

            public event Action<NpcSpawnEvent> NpcSpawned
            {
                add { _gate.ThrowIfRevoked(); _events.NpcSpawned.Add(_moduleId, value); }
                remove => _events.NpcSpawned.Remove(_moduleId, value);
            }

            public event Action<NpcSpawnEvent> NpcDespawned
            {
                add { _gate.ThrowIfRevoked(); _events.NpcDespawned.Add(_moduleId, value); }
                remove => _events.NpcDespawned.Remove(_moduleId, value);
            }

            public event Action<KnubotChatOpenedEvent> KnubotChatOpened
            {
                add { _gate.ThrowIfRevoked(); _events.KnubotChatOpened.Add(_moduleId, value); }
                remove => _events.KnubotChatOpened.Remove(_moduleId, value);
            }

            public event Action<MissionCompletedEvent> MissionCompleted
            {
                add { _gate.ThrowIfRevoked(); _events.MissionCompleted.Add(_moduleId, value); }
                remove => _events.MissionCompleted.Remove(_moduleId, value);
            }

            public event Action<PlayerStatChangedEvent> PlayerStatChanged
            {
                add { _gate.ThrowIfRevoked(); _events.PlayerStatChanged.Add(_moduleId, value); }
                remove => _events.PlayerStatChanged.Remove(_moduleId, value);
            }

            public event Action<GmCommandUsedEvent> GmCommandUsed
            {
                add { _gate.ThrowIfRevoked(); _events.GmCommandUsed.Add(_moduleId, value); }
                remove => _events.GmCommandUsed.Remove(_moduleId, value);
            }
        }

        private sealed class ModuleLogger : IModuleLogger
        {
            private readonly IZoneLogger _logger;
            private readonly string _prefix;

            public ModuleLogger(IZoneLogger logger, string moduleId)
            {
                _logger = logger;
                _prefix = "[" + moduleId + "] ";
            }

            public void Debug(string message) => _logger.Debug(_prefix + message);

            public void Info(string message) => _logger.Info(_prefix + message);

            public void Warn(string message) => _logger.Warn(_prefix + message);

            public void Error(string message) => _logger.Error(_prefix + message);

            public void Error(Exception exception, string message) => _logger.Error(exception, _prefix + message);
        }
    }
}
