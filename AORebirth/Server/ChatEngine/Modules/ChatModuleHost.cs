namespace ChatEngine.Modules
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Security.Cryptography;
    using System.Text.Json;
    using System.Threading;

    using AORebirth.ChatModules;
    using AORebirth.ChatModules.Channels;
    using AORebirth.ChatModules.Moderation;
    using AORebirth.ChatModules.Players;
    using AORebirth.Core.GameData;

    using ChatEngine.Channels;
    using ChatEngine.CoreClient;
    using ChatEngine.CoreServer;
    using ChatEngine.Packets;

    using NLog;

    /// <summary>
    /// Loads the external chat modules named in Config/ChatModules.json once at startup, each into its own load context,
    /// and connects them to the channels: modules see what is said in channels (to relay it out of the game) and post into
    /// channels (to relay outside text in), and may claim channel commands such as !level that are hidden from the channel
    /// and answered privately, and may filter player lines (channels and vicinity) before anyone receives them. With no
    /// ChatModules.json nothing is loaded and every hook is a no-op.
    /// Modules are trusted code running in the chat process; there is no unloading or hot reload.
    /// </summary>
    internal sealed class ChatModuleHost
    {
        internal const int MaxSenderNameLength = 64;

        internal const int MaxTextLength = 1024;

        /// <summary>Distinct module sender names kept for the life of the process.</summary>
        internal const int MaxSenderIdentities = 65536;

        /// <summary>Longest command name after its prefix character.</summary>
        internal const int MaxCommandNameLength = 32;

        /// <summary>
        /// Module senders get chat wire ids from here up; BotService bots start at 0xE0000000, so the two ranges cannot meet
        /// within <see cref="MaxSenderIdentities"/>.
        /// </summary>
        private const uint FirstSenderWireId = 0xD0000000;

        /// <summary>A line filter slower than this is logged: it runs on the thread delivering chat.</summary>
        internal const double SlowFilterMilliseconds = 20;

        internal const int MaxOptionValueLength = 64;

        private static readonly int ApiMajorVersion = typeof(IChatModule).Assembly.GetName().Version?.Major ?? 0;

        private static readonly Logger Log = LogManager.GetLogger("ChatModules");

        private static readonly TimeSpan DeliveryStopTimeout = TimeSpan.FromSeconds(2);

        private readonly ChatServer server;

        private readonly List<LoadedModule> modules = new List<LoadedModule>();

        private readonly object senderSync = new object();

        private readonly Dictionary<string, Sender> senders = new Dictionary<string, Sender>(StringComparer.OrdinalIgnoreCase);

        private Dictionary<string, List<string>> capabilities =
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        private ChatModuleDelivery[] deliveries = Array.Empty<ChatModuleDelivery>();

        private uint nextSenderWireId = FirstSenderWireId;

        /// <summary>Built during load, before the listener opens, then only read; swapped whole.</summary>
        private CommandTable commandTable = CommandTable.Empty;

        /// <summary>The client options by name; replaced whole while modules load.</summary>
        private Dictionary<string, ClientOptionEntry> clientOptions =
            new Dictionary<string, ClientOptionEntry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The modules' line filters in load order; swapped whole.</summary>
        private LineFilterEntry[] lineFilters = Array.Empty<LineFilterEntry>();

        private ChatModuleHost(ChatServer server)
        {
            this.server = server;
        }

        public int Count => this.modules.Count;

        public static ChatModuleHost Load(ChatServer server)
        {
            if (server == null)
            {
                throw new ArgumentNullException("server");
            }

            var host = new ChatModuleHost(server);
            string settingsPath = ChatModulesSettings.ResolvePath(GameDataPaths.ResolveRuntimeRoot());
            if (settingsPath == null)
            {
                Log.Info("Chat modules: no " + ChatModulesSettings.ConfigFileName + "; no modules loaded.");
                return host;
            }

            ChatModulesSettings settings = ChatModulesSettings.Load(settingsPath);
            string modulesDirectory = settings.ResolveModulesDirectory(settingsPath);
            var required = new HashSet<string>(settings.Required ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            host.capabilities = LoadCapabilities(settings);
            Log.Info("Chat modules: config=" + settingsPath + " directory=" + modulesDirectory + " enabled="
                + (settings.Enabled?.Count ?? 0));

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in settings.Enabled ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                {
                    continue;
                }

                try
                {
                    host.LoadModule(id, modulesDirectory);
                }
                catch (Exception exception)
                {
                    Log.Error(exception, "Chat module " + id + " failed to load.");
                    if (required.Contains(id))
                    {
                        host.Shutdown();
                        throw new InvalidOperationException("Required chat module " + id + " failed to load.", exception);
                    }
                }
            }

            return host;
        }

        /// <summary>A character said <paramref name="text"/> in <paramref name="channel"/>. Called on the client's network thread.</summary>
        public void PublishPlayerMessage(ChannelBase channel, uint characterId, string characterName, string text)
        {
            this.Publish(channel, ChatMessageSource.Player, characterId, characterName, text, null);
        }

        /// <summary>
        /// When <paramref name="text"/> starts with a module's registered command, queues it to that module and returns true:
        /// the caller then shows the line to nobody. Called on the client's network thread; runs no module code.
        /// </summary>
        public bool TryConsumeCommand(ChannelBase channel, uint characterId, string characterName,
            AORebirth.Core.Security.StaffAccess access, string text)
        {
            CommandTable table = Volatile.Read(ref this.commandTable);
            if (table.Commands.Count == 0 || channel == null || string.IsNullOrEmpty(text)
                || table.Prefixes.IndexOf(text[0]) < 0)
            {
                return false;
            }

            int end = 1;
            while (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                end++;
            }

            CommandEntry entry;
            if (end - 1 > MaxCommandNameLength || !table.Commands.TryGetValue(text.Substring(0, end), out entry))
            {
                return false;
            }

            var command = new ModuleCommand(this, Describe(channel), characterId, characterName,
                access ?? AORebirth.Core.Security.StaffAccess.None, entry.Name,
                text.Substring(end).Trim(), text, DateTime.UtcNow);
            if (!entry.Delivery.EnqueueCommand(
                    entry.Name,
                    () => entry.Handler(command),
                    () => this.SendSystem(characterId, entry.Name + " failed.")))
            {
                this.SendSystem(characterId, entry.Name + " is busy; try again in a moment.");
            }

            return true;
        }

        /// <summary>
        /// The client set the module option <paramref name="name"/> to <paramref name="value"/>, or asks for it with an
        /// empty value. The answer goes to that client alone. An option no module has gets no answer. Called on the
        /// client's network thread; runs no module code.
        /// </summary>
        public void HandleClientOption(uint characterId, string name, string value)
        {
            ClientOptionEntry entry;
            value = (value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name) || value.Length > MaxOptionValueLength
                || !Volatile.Read(ref this.clientOptions).TryGetValue(name, out entry))
            {
                return;
            }

            entry.Delivery.EnqueueCommand(
                entry.Name,
                () =>
                {
                    ChatPlayerInfo player = this.FindPlayer(characterId);
                    string answer = player == null ? null : entry.Handler(player, value);
                    Client client;
                    if (answer != null && this.server.ConnectedClients.TryGetValue(characterId, out client) && client != null)
                    {
                        client.Send(ClientOption.Create(entry.Name, answer));
                    }
                },
                () => { });
        }

        /// <summary>A BotService bot said <paramref name="text"/> in <paramref name="channel"/>.</summary>
        public void PublishBotMessage(ChannelBase channel, uint botWireId, string botName, string text)
        {
            this.Publish(channel, ChatMessageSource.Bot, botWireId, botName, text, null);
        }

        /// <summary>
        /// Runs the modules' line filters over a player's line before anyone receives it: a channel line when
        /// <paramref name="channel"/> is set, else a vicinity line of <paramref name="vicinityType"/>. A blocked line's
        /// notice is sent to the speaker here. Called on the delivering thread; runs module code synchronously.
        /// </summary>
        public ChatFilterOutcome FilterPlayerLine(ChannelBase channel, VicinityChatType vicinityType, uint senderId,
            string senderName, int senderGmLevel, string text)
        {
            LineFilterEntry[] filters = Volatile.Read(ref this.lineFilters);
            if (filters.Length == 0 || string.IsNullOrEmpty(text))
            {
                return ChatFilterOutcome.Unchanged(text);
            }

            ChatLineScope scope = channel == null ? ChatLineScope.Vicinity : ChatLineScope.Channel;
            ChatChannelInfo info = channel == null ? null : Describe(channel);
            DateTime timestamp = DateTime.UtcNow;
            string current = text;
            string replacedBy = null;

            // For readers who opted out of an optional replacement: the line without it.
            string original = null;
            Func<uint, bool> keepsOriginal = null;
            foreach (LineFilterEntry entry in filters)
            {
                ChatFilterResult result;
                long started = Stopwatch.GetTimestamp();
                try
                {
                    result = entry.Filter.Filter(new ChatLine(scope, info, vicinityType, senderId, senderName, senderGmLevel,
                        current, text, timestamp)) ?? ChatFilterResult.Pass;
                }
                catch (Exception exception)
                {
                    entry.ReportFailure(exception);
                    continue;
                }
                finally
                {
                    entry.CheckDuration(started);
                }

                if (result.Action == ChatFilterAction.Block)
                {
                    string notice = (result.Notice ?? string.Empty).Trim();
                    if (notice.Length > 0)
                    {
                        this.SendSystem(senderId, notice.Length > MaxTextLength ? notice.Substring(0, MaxTextLength) : notice);
                    }

                    return new ChatFilterOutcome(current, entry.ModuleId, replacedBy);
                }

                if (result.Action == ChatFilterAction.Replace)
                {
                    if (string.IsNullOrEmpty(result.Text) || result.Text.Length > MaxTextLength)
                    {
                        entry.ReportInvalidReplacement(result.Text?.Length ?? 0);
                    }
                    else if (!string.Equals(result.Text, current, StringComparison.Ordinal))
                    {
                        Func<uint, bool> keeps = result.KeepsOriginal;
                        if (keeps == null)
                        {
                            // A replacement for everyone: nobody may get the text from before it.
                            original = null;
                            keepsOriginal = null;
                        }
                        else if (original == null)
                        {
                            original = current;
                            keepsOriginal = entry.Guard(keeps);
                        }
                        else
                        {
                            // Two optional replacements: the text before both is only for a reader who opted out of both.
                            Func<uint, bool> first = keepsOriginal;
                            Func<uint, bool> second = entry.Guard(keeps);
                            keepsOriginal = reader => first(reader) && second(reader);
                        }

                        current = result.Text;
                        replacedBy = replacedBy == null ? entry.ModuleId : replacedBy + "," + entry.ModuleId;
                    }
                }
            }

            return new ChatFilterOutcome(current, null, replacedBy, original, keepsOriginal);
        }

        /// <summary>Adds a module's line filter at the end of the chain; done while modules load.</summary>
        internal void AddLineFilter(string moduleId, IChatLineFilter filter)
        {
            if (filter == null)
            {
                throw new ArgumentNullException(nameof(filter));
            }

            LineFilterEntry[] current = this.lineFilters;
            var next = new LineFilterEntry[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = new LineFilterEntry(moduleId, filter);
            Volatile.Write(ref this.lineFilters, next);
        }

        /// <summary>Adds a module's client option, answered on <paramref name="delivery"/>; done while modules load.</summary>
        internal void AddClientOption(string name, Func<ChatPlayerInfo, string, string> handler, ChatModuleDelivery delivery)
        {
            var next = new Dictionary<string, ClientOptionEntry>(this.clientOptions, StringComparer.OrdinalIgnoreCase);
            next.Add(name, new ClientOptionEntry(name, handler, delivery));
            Volatile.Write(ref this.clientOptions, next);
            delivery.EnsureStarted();
        }

        public void Shutdown()
        {
            Volatile.Write(ref this.lineFilters, Array.Empty<LineFilterEntry>());
            ChatModuleDelivery[] stopping = this.deliveries;
            this.deliveries = Array.Empty<ChatModuleDelivery>();
            foreach (ChatModuleDelivery delivery in stopping)
            {
                delivery.Stop(DeliveryStopTimeout);
            }

            for (int i = this.modules.Count - 1; i >= 0; i--)
            {
                ShutdownEntries(this.modules[i].Id, this.modules[i].Entries);
            }

            this.modules.Clear();
        }

        private static void ShutdownEntries(string moduleId, IEnumerable<IChatModule> entries)
        {
            foreach (IChatModule entry in entries)
            {
                try
                {
                    entry.Shutdown();
                }
                catch (Exception exception)
                {
                    Log.Error(exception, "Chat module " + moduleId + " failed to shut down.");
                }
            }
        }

        private static Dictionary<string, List<string>> LoadCapabilities(ChatModulesSettings settings)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ChatModuleCapabilities.ReadChannels,
                ChatModuleCapabilities.PostChannels,
                ChatModuleCapabilities.ConsumeCommands,
                ChatModuleCapabilities.FilterChat,
                ChatModuleCapabilities.MessagePlayers,
            };
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (settings.Capabilities == null)
            {
                return result;
            }

            foreach (KeyValuePair<string, List<string>> entry in settings.Capabilities)
            {
                var granted = new List<string>();
                foreach (string name in entry.Value ?? new List<string>())
                {
                    if (known.Contains(name))
                    {
                        granted.Add(name);
                    }
                    else
                    {
                        Log.Warn("Chat modules: unknown capability '" + name + "' for module " + entry.Key + " ignored.");
                    }
                }

                result[entry.Key] = granted;
                Log.Info("Chat modules: " + entry.Key + " capabilities=" + (granted.Count == 0 ? "none" : string.Join(",", granted)));
            }

            return result;
        }

        private static void CheckApiVersion(Assembly assembly)
        {
            AssemblyName api = assembly.GetReferencedAssemblies().FirstOrDefault(reference =>
                string.Equals(reference.Name, ChatModuleLoadContext.SharedAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (api == null)
            {
                throw new InvalidDataException("Chat module does not reference " + ChatModuleLoadContext.SharedAssemblyName + ".");
            }

            if ((api.Version?.Major ?? -1) != ApiMajorVersion)
            {
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                    "Chat module was built against chat module API {0}; this engine provides {1}.", api.Version, ApiMajorVersion));
            }
        }

        private static ChatChannelInfo Describe(ChannelBase channel)
        {
            return new ChatChannelInfo(
                (byte)channel.channelType,
                channel.channelType.ToString(),
                channel.ChannelId,
                channel.ChannelName);
        }

        private static bool IsValidSenderName(string name)
        {
            if (name.Length == 0 || name.Length > MaxSenderNameLength)
            {
                return false;
            }

            foreach (char c in name)
            {
                if (char.IsControl(c))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>One prefix character (punctuation or symbol, not '.' or '/'), then 1 to 32 letters, digits, '-' or '_'.</summary>
        private static bool IsValidCommandName(string name)
        {
            if (name == null || name.Length < 2 || name.Length > MaxCommandNameLength + 1)
            {
                return false;
            }

            char prefix = name[0];
            if (prefix == '.' || prefix == '/' || !(char.IsPunctuation(prefix) || char.IsSymbol(prefix)))
            {
                return false;
            }

            for (int i = 1; i < name.Length; i++)
            {
                char c = name[i];
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        private void LoadModule(string id, string modulesDirectory)
        {
            string moduleDirectory = Path.GetFullPath(Path.Combine(modulesDirectory, id));
            string manifestPath = Path.Combine(moduleDirectory, ChatModuleManifest.FileName);
            if (!File.Exists(manifestPath))
            {
                throw new FileNotFoundException("Chat module manifest not found.", manifestPath);
            }

            ChatModuleManifest manifest;
            using (FileStream stream = File.OpenRead(manifestPath))
            {
                manifest = JsonSerializer.Deserialize<ChatModuleManifest>(stream, ChatModulesSettings.JsonOptions)
                    ?? throw new InvalidDataException("Empty chat module manifest: " + manifestPath);
            }

            if (!string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Chat module manifest id '" + manifest.Id + "' does not match enabled id '" + id + "'.");
            }

            if (string.IsNullOrWhiteSpace(manifest.Assembly))
            {
                throw new InvalidDataException("Chat module manifest names no assembly: " + manifestPath);
            }

            string assemblyPath = Path.GetFullPath(Path.Combine(moduleDirectory, manifest.Assembly));
            if (!assemblyPath.StartsWith(moduleDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Chat module assembly must be inside the module folder: " + manifest.Assembly);
            }

            if (!File.Exists(assemblyPath))
            {
                throw new FileNotFoundException("Chat module assembly not found.", assemblyPath);
            }

            var loadContext = new ChatModuleLoadContext(manifest.Id, assemblyPath);
            Assembly assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            CheckApiVersion(assembly);

            Type[] entryTypes = assembly.GetExportedTypes()
                .Where(type => type.IsClass && !type.IsAbstract && typeof(IChatModule).IsAssignableFrom(type))
                .ToArray();
            if (entryTypes.Length == 0)
            {
                throw new InvalidDataException("Chat module assembly has no public IChatModule: " + assemblyPath);
            }

            List<string> granted;
            this.capabilities.TryGetValue(manifest.Id, out granted);
            var delivery = new ChatModuleDelivery(manifest.Id, Log);
            var context = new ModuleContext(this, manifest.Id, moduleDirectory, new Gate(manifest.Id, granted), delivery);
            var entries = new List<IChatModule>(entryTypes.Length);
            try
            {
                foreach (Type type in entryTypes)
                {
                    var entry = (IChatModule)(Activator.CreateInstance(type)
                        ?? throw new InvalidOperationException("Could not create " + type.FullName));
                    entry.Initialize(context);
                    entries.Add(entry);
                }
            }
            catch
            {
                context.View.EndRegistration();
                context.EndFilterRegistration();
                context.EndOptionRegistration();
                delivery.Stop(DeliveryStopTimeout);
                ShutdownEntries(manifest.Id, entries);
                throw;
            }

            List<CommandEntry> registered = context.View.EndRegistration();
            List<IChatLineFilter> filters = context.EndFilterRegistration();
            foreach (IChatLineFilter filter in filters)
            {
                this.AddLineFilter(manifest.Id, filter);
            }

            if (filters.Count > 0)
            {
                Log.Info("Chat module " + manifest.Id + " line filters: " + filters.Count);
            }

            if (registered.Count > 0)
            {
                CommandTable table = this.commandTable;
                var commands = new Dictionary<string, CommandEntry>(table.Commands, StringComparer.OrdinalIgnoreCase);
                foreach (CommandEntry command in registered)
                {
                    commands.Add(command.Name, command);
                }

                Volatile.Write(ref this.commandTable, new CommandTable(commands));
                delivery.EnsureStarted();
                Log.Info("Chat module " + manifest.Id + " commands: " + string.Join(", ", registered.Select(x => x.Name)));
            }

            List<ClientOptionEntry> options = context.EndOptionRegistration();
            if (options.Count > 0)
            {
                foreach (ClientOptionEntry option in options)
                {
                    this.AddClientOption(option.Name, option.Handler, delivery);
                }

                Log.Info("Chat module " + manifest.Id + " client options: " + string.Join(", ", options.Select(x => x.Name)));
            }

            this.modules.Add(new LoadedModule(manifest.Id, entries));
            ChatModuleDelivery[] current = this.deliveries;
            var next = new ChatModuleDelivery[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = delivery;
            this.deliveries = next;

            Log.Info(string.Format(CultureInfo.InvariantCulture,
                "Chat module loaded id={0} version={1} assembly={2} sha256={3} entries={4}",
                manifest.Id,
                string.IsNullOrWhiteSpace(manifest.Version) ? "?" : manifest.Version,
                Path.GetFileName(assemblyPath),
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assemblyPath))),
                entries.Count));
        }

        private void Publish(ChannelBase channel, ChatMessageSource source, uint senderId, string senderName, string text,
            string sourceModuleId)
        {
            if (channel == null)
            {
                return;
            }

            ChatModuleDelivery[] targets = this.deliveries;
            ChatChannelMessage message = null;
            foreach (ChatModuleDelivery delivery in targets)
            {
                if (!delivery.HasSubscribers
                    || string.Equals(delivery.ModuleId, sourceModuleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Built only when some other module listens.
                message = message ?? new ChatChannelMessage(
                    Describe(channel), source, senderId, senderName, text, DateTime.UtcNow, sourceModuleId);
                delivery.Enqueue(message);
            }
        }

        private ChannelBase FindChannel(byte type, uint id)
        {
            lock (this.server.Channels)
            {
                foreach (ChannelBase channel in this.server.Channels)
                {
                    if ((byte)channel.channelType == type && channel.ChannelId == id)
                    {
                        return channel;
                    }
                }
            }

            return null;
        }

        private IReadOnlyList<ChatChannelInfo> ListChannels()
        {
            ChannelBase[] snapshot;
            lock (this.server.Channels)
            {
                snapshot = this.server.Channels.ToArray();
            }

            var result = new ChatChannelInfo[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                result[i] = Describe(snapshot[i]);
            }

            return result;
        }

        private ChatPostResult Post(string moduleId, byte type, uint id, string senderName, string text)
        {
            string name = (senderName ?? string.Empty).Trim();
            if (!IsValidSenderName(name))
            {
                return ChatPostResult.InvalidSenderName;
            }

            if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            {
                return ChatPostResult.InvalidText;
            }

            ChannelBase channel = this.FindChannel(type, id);
            if (channel == null)
            {
                return ChatPostResult.ChannelNotFound;
            }

            Sender sender;
            if (!this.TryGetSender(name, out sender))
            {
                return ChatPostResult.SenderLimitReached;
            }

            channel.BotMessage(sender.WireId, sender.Name, text);
            ChatLogger.WriteString(channel.ChannelName, text, sender.Name + " [module " + moduleId + "]");
            this.Publish(channel, ChatMessageSource.Module, sender.WireId, sender.Name, text, moduleId);
            return ChatPostResult.Posted;
        }

        /// <summary>A tell from a module sender to one online character, for <see cref="IChatCommand.ReplyPrivate"/>.</summary>
        private ChatPostResult Tell(uint characterId, string senderName, string text)
        {
            string name = (senderName ?? string.Empty).Trim();
            if (!IsValidSenderName(name))
            {
                return ChatPostResult.InvalidSenderName;
            }

            if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            {
                return ChatPostResult.InvalidText;
            }

            Client client;
            if (!this.server.ConnectedClients.TryGetValue(characterId, out client) || client == null)
            {
                return ChatPostResult.RecipientOffline;
            }

            Sender sender;
            if (!this.TryGetSender(name, out sender))
            {
                return ChatPostResult.SenderLimitReached;
            }

            if (!client.KnownClients.Contains(sender.WireId))
            {
                client.Send(NameLookupResult.Create(sender.WireId, sender.Name));
                client.KnownClients.Add(sender.WireId);
            }

            client.Send(MsgPrivate.Create(sender.WireId, text));
            return ChatPostResult.Posted;
        }

        private void SendSystem(uint characterId, string text)
        {
            Client client;
            if (this.server.ConnectedClients.TryGetValue(characterId, out client) && client != null)
            {
                client.Send(MsgSystem.Create(text));
            }
        }

        private static ChatPlayerInfo DescribePlayer(Client client)
        {
            return client == null || client.IsBot || client.Character == null
                ? null
                : new ChatPlayerInfo(client.Character.CharacterId, client.Character.characterName,
                    client.Character.CharacterGMLevel);
        }

        private ChatPlayerInfo FindPlayer(uint characterId)
        {
            Client client;
            return this.server.ConnectedClients.TryGetValue(characterId, out client) ? DescribePlayer(client) : null;
        }

        private ChatPlayerInfo FindPlayerByName(string name)
        {
            string wanted = (name ?? string.Empty).Trim();
            if (wanted.Length == 0)
            {
                return null;
            }

            foreach (Client client in this.server.ConnectedClients.Values)
            {
                if (client != null && !client.IsBot && client.Character != null
                    && string.Equals(client.Character.characterName, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return DescribePlayer(client);
                }
            }

            return null;
        }

        private ChatPostResult SendPlayerSystemMessage(uint characterId, string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxTextLength)
            {
                return ChatPostResult.InvalidText;
            }

            Client client;
            if (!this.server.ConnectedClients.TryGetValue(characterId, out client) || client == null || client.IsBot)
            {
                return ChatPostResult.RecipientOffline;
            }

            client.Send(MsgSystem.Create(text));
            return ChatPostResult.Posted;
        }

        /// <summary>
        /// One stable wire id per sender name: clients cache the name per id for the session, so an id must never change
        /// name. The first spelling seen is the one shown.
        /// </summary>
        private bool TryGetSender(string name, out Sender sender)
        {
            lock (this.senderSync)
            {
                if (this.senders.TryGetValue(name, out sender))
                {
                    return true;
                }

                if (this.senders.Count >= MaxSenderIdentities)
                {
                    return false;
                }

                uint wireId;
                do
                {
                    wireId = this.nextSenderWireId++;
                }
                while (this.server.ConnectedClients.ContainsKey(wireId));

                sender = new Sender(wireId, name);
                this.senders[name] = sender;
                return true;
            }
        }

        private sealed class Sender
        {
            public Sender(uint wireId, string name)
            {
                this.WireId = wireId;
                this.Name = name;
            }

            public uint WireId { get; }

            public string Name { get; }
        }

        /// <summary>One module's line filter, with rate-limited reporting of its failures and slowness.</summary>
        private sealed class LineFilterEntry
        {
            private long failures;

            private long slow;

            private long invalid;

            public LineFilterEntry(string moduleId, IChatLineFilter filter)
            {
                this.ModuleId = moduleId;
                this.Filter = filter;
            }

            public string ModuleId { get; }

            /// <summary>The module's reader choice; a reader it fails for gets the filtered line.</summary>
            public Func<uint, bool> Guard(Func<uint, bool> keepsOriginal)
            {
                return reader =>
                {
                    try
                    {
                        return keepsOriginal(reader);
                    }
                    catch (Exception exception)
                    {
                        this.ReportFailure(exception);
                        return false;
                    }
                };
            }

            public IChatLineFilter Filter { get; }

            public void ReportFailure(Exception exception)
            {
                long count = Interlocked.Increment(ref this.failures);
                if (count == 1 || count % 1000 == 0)
                {
                    Log.Error(exception, "Chat module " + this.ModuleId + " line filter failed (" + count
                        + " so far); the line went on as it was.");
                }
            }

            public void ReportInvalidReplacement(int length)
            {
                long count = Interlocked.Increment(ref this.invalid);
                if (count == 1 || count % 1000 == 0)
                {
                    Log.Warn("Chat module " + this.ModuleId + " line filter replaced a line with " + length
                        + " characters (1 to " + MaxTextLength + " allowed); ignored (" + count + " so far).");
                }
            }

            public void CheckDuration(long started)
            {
                double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (elapsed < SlowFilterMilliseconds)
                {
                    return;
                }

                long count = Interlocked.Increment(ref this.slow);
                if (count == 1 || count % 1000 == 0)
                {
                    Log.Warn(string.Format(CultureInfo.InvariantCulture,
                        "Chat module {0} line filter took {1:0.0} ms ({2} slow so far); it runs on the chat delivery thread.",
                        this.ModuleId, elapsed, count));
                }
            }
        }

        private sealed class CommandTable
        {
            public static readonly CommandTable Empty =
                new CommandTable(new Dictionary<string, CommandEntry>(StringComparer.OrdinalIgnoreCase));

            public CommandTable(Dictionary<string, CommandEntry> commands)
            {
                this.Commands = commands;
                this.Prefixes = new string(commands.Keys.Select(x => x[0]).Distinct().ToArray());
            }

            public Dictionary<string, CommandEntry> Commands { get; }

            /// <summary>The distinct first characters of the names: most lines are rejected on this alone.</summary>
            public string Prefixes { get; }
        }

        private sealed class ClientOptionEntry
        {
            public ClientOptionEntry(string name, Func<ChatPlayerInfo, string, string> handler, ChatModuleDelivery delivery)
            {
                this.Name = name;
                this.Handler = handler;
                this.Delivery = delivery;
            }

            public string Name { get; }

            public Func<ChatPlayerInfo, string, string> Handler { get; }

            public ChatModuleDelivery Delivery { get; }
        }

        private sealed class CommandEntry
        {
            public CommandEntry(string name, Action<IChatCommand> handler, ChatModuleDelivery delivery)
            {
                this.Name = name;
                this.Handler = handler;
                this.Delivery = delivery;
            }

            public string Name { get; }

            public Action<IChatCommand> Handler { get; }

            public ChatModuleDelivery Delivery { get; }
        }

        private sealed class ModuleCommand : IChatCommand
        {
            private readonly ChatModuleHost host;

            private readonly AORebirth.Core.Security.StaffAccess access;

            public ModuleCommand(ChatModuleHost host, ChatChannelInfo channel, uint senderId, string senderName,
                AORebirth.Core.Security.StaffAccess access, string name, string args, string text, DateTime timestamp)
            {
                this.host = host;
                this.access = access;
                this.Channel = channel;
                this.SenderId = senderId;
                this.SenderName = senderName ?? string.Empty;
                this.SenderGmLevel = access.GmLevel;
                this.Name = name;
                this.Args = args;
                this.Text = text;
                this.Timestamp = timestamp;
            }

            public ChatChannelInfo Channel { get; }

            public uint SenderId { get; }

            public string SenderName { get; }

            public int SenderGmLevel { get; }

            public bool SenderHasPermission(string permission) => !string.IsNullOrEmpty(permission) && this.access.Has(permission);

            public string Name { get; }

            public string Args { get; }

            public string Text { get; }

            public DateTime Timestamp { get; }

            public ChatPostResult ReplyPrivate(string senderName, string text)
            {
                return this.host.Tell(this.SenderId, senderName, text);
            }
        }

        private sealed class LoadedModule
        {
            public LoadedModule(string id, List<IChatModule> entries)
            {
                this.Id = id;
                this.Entries = entries;
            }

            public string Id { get; }

            public List<IChatModule> Entries { get; }
        }

        /// <summary>A module with a Capabilities entry may use only what it lists; one without may use everything.</summary>
        private sealed class Gate
        {
            private readonly string moduleId;

            private readonly HashSet<string> granted;

            private readonly HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Gate(string moduleId, List<string> granted)
            {
                this.moduleId = moduleId;
                this.granted = granted == null ? null : new HashSet<string>(granted, StringComparer.OrdinalIgnoreCase);
            }

            public void Demand(string capability)
            {
                if (this.granted == null || this.granted.Contains(capability))
                {
                    return;
                }

                lock (this.warned)
                {
                    if (this.warned.Add(capability))
                    {
                        Log.Warn("Chat module " + this.moduleId + " used '" + capability
                            + "', which Config/ChatModules.json Capabilities does not grant it.");
                    }
                }

                throw new UnauthorizedAccessException(
                    "Chat module " + this.moduleId + " is not granted the '" + capability + "' capability.");
            }
        }

        private sealed class ModuleLogger : IChatModuleLogger
        {
            private readonly string prefix;

            public ModuleLogger(string moduleId)
            {
                this.prefix = "[ChatModule " + moduleId + "] ";
            }

            public void Debug(string message) => Log.Debug(this.prefix + message);

            public void Info(string message) => Log.Info(this.prefix + message);

            public void Warn(string message) => Log.Warn(this.prefix + message);

            public void Error(string message) => Log.Error(this.prefix + message);

            public void Error(Exception exception, string message) => Log.Error(exception, this.prefix + message);
        }

        private sealed class ModuleContext : IChatModuleContext
        {
            private readonly Gate gate;

            private readonly ChatModuleHost host;

            private readonly ChatModuleDelivery delivery;

            private readonly object filterSync = new object();

            /// <summary>Client options added during Initialize; null once registration has ended.</summary>
            private List<ClientOptionEntry> pendingOptions = new List<ClientOptionEntry>();

            /// <summary>Filters added during Initialize; null once registration has ended.</summary>
            private List<IChatLineFilter> pendingFilters = new List<IChatLineFilter>();

            public ModuleContext(ChatModuleHost host, string moduleId, string moduleDirectory, Gate gate,
                ChatModuleDelivery delivery)
            {
                this.host = host;
                this.delivery = delivery;
                this.gate = gate;
                this.ModuleId = moduleId;
                this.ModuleDirectory = moduleDirectory;
                this.Log = new ModuleLogger(moduleId);
                this.View = new ChannelsView(host, moduleId, gate, delivery);
                this.Players = new PlayersView(host, gate);
            }

            public IChatPlayers Players { get; }

            public void RegisterLineFilter(IChatLineFilter filter)
            {
                this.gate.Demand(ChatModuleCapabilities.FilterChat);
                if (filter == null)
                {
                    throw new ArgumentNullException(nameof(filter));
                }

                lock (this.filterSync)
                {
                    if (this.pendingFilters == null)
                    {
                        throw new InvalidOperationException("Chat line filters can be registered only during Initialize.");
                    }

                    this.pendingFilters.Add(filter);
                }
            }

            /// <summary>Ends filter registration and returns what was added; later RegisterLineFilter calls throw.</summary>
            public List<IChatLineFilter> EndFilterRegistration()
            {
                lock (this.filterSync)
                {
                    List<IChatLineFilter> result = this.pendingFilters ?? new List<IChatLineFilter>();
                    this.pendingFilters = null;
                    return result;
                }
            }

            public void RegisterClientOption(string name, Func<ChatPlayerInfo, string, string> handler)
            {
                this.gate.Demand(ChatModuleCapabilities.MessagePlayers);
                if (handler == null)
                {
                    throw new ArgumentNullException(nameof(handler));
                }

                if (string.IsNullOrEmpty(name) || name.Length > MaxCommandNameLength
                    || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
                {
                    throw new ArgumentException("Client option '" + name + "' must be 1 to " + MaxCommandNameLength
                        + " letters, digits, '-' or '_'.", nameof(name));
                }

                lock (this.filterSync)
                {
                    if (this.pendingOptions == null)
                    {
                        throw new InvalidOperationException("Client options can be registered only during Initialize.");
                    }

                    if (this.host.clientOptions.ContainsKey(name)
                        || this.pendingOptions.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException("Client option '" + name + "' is already registered.");
                    }

                    this.pendingOptions.Add(new ClientOptionEntry(name, handler, this.delivery));
                }
            }

            /// <summary>Ends option registration and returns what was added; later RegisterClientOption calls throw.</summary>
            public List<ClientOptionEntry> EndOptionRegistration()
            {
                lock (this.filterSync)
                {
                    List<ClientOptionEntry> result = this.pendingOptions ?? new List<ClientOptionEntry>();
                    this.pendingOptions = null;
                    return result;
                }
            }

            public ChannelsView View { get; }

            public string ModuleId { get; }

            public string ModuleDirectory { get; }

            public IChatModuleLogger Log { get; }

            public IChatChannels Channels => this.View;

            public T GetConfig<T>()
                where T : class
            {
                string path = Path.Combine(this.ModuleDirectory, "config.json");
                if (!File.Exists(path))
                {
                    return null;
                }

                using (FileStream stream = File.OpenRead(path))
                {
                    return JsonSerializer.Deserialize<T>(stream, ChatModulesSettings.JsonOptions);
                }
            }
        }

        private sealed class PlayersView : IChatPlayers
        {
            private readonly ChatModuleHost host;

            private readonly Gate gate;

            public PlayersView(ChatModuleHost host, Gate gate)
            {
                this.host = host;
                this.gate = gate;
            }

            public ChatPlayerInfo Find(uint characterId)
            {
                return this.host.FindPlayer(characterId);
            }

            public ChatPlayerInfo FindByName(string name)
            {
                return this.host.FindPlayerByName(name);
            }

            public ChatPostResult SendSystemMessage(uint characterId, string text)
            {
                this.gate.Demand(ChatModuleCapabilities.MessagePlayers);
                return this.host.SendPlayerSystemMessage(characterId, text);
            }
        }

        private sealed class ChannelsView : IChatChannels
        {
            private readonly ChatModuleHost host;

            private readonly string moduleId;

            private readonly Gate gate;

            private readonly ChatModuleDelivery delivery;

            private readonly object registrationSync = new object();

            /// <summary>Commands claimed during Initialize; null once registration has ended.</summary>
            private List<CommandEntry> pendingCommands = new List<CommandEntry>();

            public ChannelsView(ChatModuleHost host, string moduleId, Gate gate, ChatModuleDelivery delivery)
            {
                this.host = host;
                this.moduleId = moduleId;
                this.gate = gate;
                this.delivery = delivery;
            }

            public int MaxSenderNameLength => ChatModuleHost.MaxSenderNameLength;

            public int MaxTextLength => ChatModuleHost.MaxTextLength;

            public event Action<ChatChannelMessage> MessagePosted
            {
                add
                {
                    this.gate.Demand(ChatModuleCapabilities.ReadChannels);
                    this.delivery.Subscribe(value);
                }

                remove
                {
                    this.delivery.Unsubscribe(value);
                }
            }

            public IReadOnlyList<ChatChannelInfo> List()
            {
                return this.host.ListChannels();
            }

            public ChatChannelInfo Find(byte type, uint id)
            {
                ChannelBase channel = this.host.FindChannel(type, id);
                return channel == null ? null : Describe(channel);
            }

            public ChatPostResult Post(byte type, uint id, string senderName, string text)
            {
                this.gate.Demand(ChatModuleCapabilities.PostChannels);
                return this.host.Post(this.moduleId, type, id, senderName, text);
            }

            public void RegisterCommand(string name, Action<IChatCommand> handler)
            {
                this.gate.Demand(ChatModuleCapabilities.ConsumeCommands);
                if (handler == null)
                {
                    throw new ArgumentNullException(nameof(handler));
                }

                if (!IsValidCommandName(name))
                {
                    throw new ArgumentException("Chat command '" + name + "' must be one prefix character other than '.' "
                        + "or '/' followed by 1 to " + MaxCommandNameLength + " letters, digits, '-' or '_'.", nameof(name));
                }

                lock (this.registrationSync)
                {
                    if (this.pendingCommands == null)
                    {
                        throw new InvalidOperationException("Chat commands can be registered only during Initialize.");
                    }

                    if (this.host.commandTable.Commands.ContainsKey(name)
                        || this.pendingCommands.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new InvalidOperationException("Chat command '" + name + "' is already registered.");
                    }

                    this.pendingCommands.Add(new CommandEntry(name, handler, this.delivery));
                }
            }

            /// <summary>Ends registration and returns what was claimed; later RegisterCommand calls throw.</summary>
            public List<CommandEntry> EndRegistration()
            {
                lock (this.registrationSync)
                {
                    List<CommandEntry> result = this.pendingCommands ?? new List<CommandEntry>();
                    this.pendingCommands = null;
                    return result;
                }
            }
        }
    }

    /// <summary>What the line filters made of a player's line: the text to deliver, or which module blocked it.</summary>
    internal readonly struct ChatFilterOutcome
    {
        private readonly Func<uint, bool> keepsOriginal;

        public ChatFilterOutcome(string text, string blockedBy, string replacedBy, string originalText = null,
            Func<uint, bool> keepsOriginal = null)
        {
            this.OriginalText = originalText;
            this.keepsOriginal = keepsOriginal;
            this.Text = text;
            this.BlockedBy = blockedBy;
            this.ReplacedBy = replacedBy;
        }

        /// <summary>The text to deliver; meaningless when <see cref="Blocked"/>.</summary>
        public string Text { get; }

        /// <summary>The module whose filter blocked the line, or null.</summary>
        public string BlockedBy { get; }

        /// <summary>The modules (comma-separated) whose filters changed the text, or null.</summary>
        public string ReplacedBy { get; }

        /// <summary>The line without its optional replacements, or null when every reader gets <see cref="Text"/>.</summary>
        public string OriginalText { get; }

        /// <summary>Whether this reader gets <see cref="OriginalText"/> instead of <see cref="Text"/>.</summary>
        public bool KeepsOriginal(uint readerId) => this.OriginalText != null && this.keepsOriginal(readerId);

        public bool Blocked => this.BlockedBy != null;

        public bool Replaced => this.ReplacedBy != null;

        public static ChatFilterOutcome Unchanged(string text) => new ChatFilterOutcome(text, null, null);
    }
}
