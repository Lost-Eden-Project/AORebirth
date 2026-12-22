namespace ChatEngine.CoreServer
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;

    /// <summary>
    /// The World reservations bots hold. World keeps one per character and answers a second request with the same one, so
    /// a bot that logs in over its own earlier session shares it: it is given back when the last holder lets go.
    /// </summary>
    internal sealed class SharedReservations
    {
        private readonly object sync = new object();
        private readonly Dictionary<int, int> holders = new Dictionary<int, int>();
        private readonly Action<int> release;

        public SharedReservations(Action<int> release)
        {
            if (release == null) throw new ArgumentNullException("release");
            this.release = release;
        }

        /// <summary>
        /// One more holder. <paramref name="reserve"/> throws when refused; when <paramref name="activate"/> fails the
        /// reservation goes back unless an earlier session still holds it.
        /// </summary>
        public IDisposable Acquire(int characterId, Action<int> reserve, Action<int> activate)
        {
            if (reserve == null) throw new ArgumentNullException("reserve");
            if (activate == null) throw new ArgumentNullException("activate");
            lock (this.sync)
            {
                int count;
                this.holders.TryGetValue(characterId, out count);
                reserve(characterId);
                try
                {
                    activate(characterId);
                }
                catch
                {
                    if (count == 0) this.release(characterId);
                    throw;
                }

                this.holders[characterId] = count + 1;
                return new Holder(this, characterId);
            }
        }

        private void Release(int characterId)
        {
            lock (this.sync)
            {
                int count = this.holders[characterId] - 1;
                if (count > 0)
                {
                    this.holders[characterId] = count;
                    return;
                }

                this.holders.Remove(characterId);
                this.release(characterId);
            }
        }

        private sealed class Holder : IDisposable
        {
            private readonly int characterId;
            private SharedReservations owner;

            public Holder(SharedReservations owner, int characterId)
            {
                this.owner = owner;
                this.characterId = characterId;
            }

            public void Dispose()
            {
                SharedReservations held = System.Threading.Interlocked.Exchange(ref this.owner, null);
                if (held != null) held.Release(this.characterId);
            }
        }
    }

    /// <summary>Serializes accepted chat owners and their disconnect side effects.</summary>
    internal sealed class ChatSessionOwnership<TClient> where TClient : class
    {
        private readonly object sync = new object();
        private readonly ConcurrentDictionary<uint, TClient> clients = new ConcurrentDictionary<uint, TClient>();
        private readonly Dictionary<uint, IDisposable> ownershipLeases = new Dictionary<uint, IDisposable>();
        private readonly ConditionalWeakTable<TClient, object> retired = new ConditionalWeakTable<TClient, object>();

        public IReadOnlyDictionary<uint, TClient> Clients { get { return this.clients; } }

        public bool Register(uint characterId, TClient client, Func<IDisposable> acquireOwnership)
        {
            TClient replaced;
            return this.Register(characterId, client, acquireOwnership, out replaced);
        }

        /// <summary>
        /// True when <paramref name="client"/> is the session that speaks for <paramref name="characterId"/> now. A
        /// session another login replaced is not: it hears of no kick, so it must not act for the character either.
        /// </summary>
        public bool IsCurrent(uint characterId, TClient client)
        {
            TClient current;
            return this.clients.TryGetValue(characterId, out current) && ReferenceEquals(current, client);
        }

        /// <summary>
        /// Makes <paramref name="client"/> the character's session. <paramref name="replaced"/> is the session it took
        /// over from, if any, for the caller to close.
        /// </summary>
        public bool Register(uint characterId, TClient client, Func<IDisposable> acquireOwnership, out TClient replaced)
        {
            replaced = null;
            if (client == null) throw new ArgumentNullException("client");
            lock (this.sync)
            {
                object closed;
                if (this.retired.TryGetValue(client, out closed)) return false;
                foreach (var registered in this.clients)
                    if (registered.Key != characterId && ReferenceEquals(registered.Value, client))
                        throw new InvalidOperationException("A chat session already owns another character.");
                // Acquire before retiring the current owner. A failed online write or
                // lease acquisition must leave the accepted owner and its lease intact.
                IDisposable acquired = acquireOwnership == null ? null : acquireOwnership();
                if (acquireOwnership != null && acquired == null)
                    throw new InvalidOperationException("Chat ownership acquisition returned no lease.");
                TClient previous;
                IDisposable previousLease;
                this.ownershipLeases.TryGetValue(characterId, out previousLease);
                if (this.clients.TryGetValue(characterId, out previous) && !ReferenceEquals(previous, client))
                {
                    this.retired.GetValue(previous, ignored => new object());
                    replaced = previous;
                }

                this.clients[characterId] = client;
                if (acquired == null) this.ownershipLeases.Remove(characterId);
                else this.ownershipLeases[characterId] = acquired;
                if (previousLease != null) previousLease.Dispose();
                return true;
            }
        }

        public bool Disconnect(uint characterId, TClient client, Action<uint> clearOnline, Action<uint> removeLocalState)
        {
            if (client == null) throw new ArgumentNullException("client");
            lock (this.sync)
            {
                this.retired.GetValue(client, ignored => new object());
                TClient current;
                if (!this.clients.TryGetValue(characterId, out current) || !ReferenceEquals(current, client))
                {
                    // A failed repeated selection may have changed the client's character
                    // field. Release only the registration actually owned by this object.
                    bool found = false;
                    foreach (var registered in this.clients)
                        if (ReferenceEquals(registered.Value, client))
                        {
                            characterId = registered.Key;
                            found = true;
                            break;
                        }
                    if (!found) return false;
                }

                // Registration cannot publish a replacement or mark it online while this
                // cleanup runs. The caller additionally guards any live zone ownership.
                IDisposable ownership;
                this.ownershipLeases.TryGetValue(characterId, out ownership);
                this.ownershipLeases.Remove(characterId);
                try
                {
                    // Release this chat owner's reference before guarded cleanup. A
                    // replacement/zone lease still prevents its Online state being cleared.
                    if (ownership != null) ownership.Dispose();
                    clearOnline(characterId);
                    return true;
                }
                finally
                {
                    try { removeLocalState(characterId); }
                    finally
                    {
                        TClient removed;
                        this.clients.TryRemove(characterId, out removed);
                    }
                }
            }
        }
    }
}
