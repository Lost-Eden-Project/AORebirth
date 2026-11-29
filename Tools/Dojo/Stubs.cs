namespace Dojo;

using AORebirth.Interfaces.Persistence.Shops;

using LostEden.Protocol.Messages;

using ZoneEngine_New.Core.Data;
using ZoneEngine_New.Core.Entities;
using ZoneEngine_New.Core.Inventory;
using ZoneEngine_New.Core.Logging;
using ZoneEngine_New.Core.Network;
using ZoneEngine_New.Core.Playfield;

using Vector3 = AORebirth.Core.Vector.Vector3;

/// <summary>Engine log to the console: warnings and errors always, the rest with --verbose. Errors are counted.</summary>
sealed class DojoLogger(bool verbose) : IZoneLogger
{
    int _errors;

    public int Errors => _errors;

    public void Debug(string message) { }

    public void Info(string message)
    {
        if (verbose)
            Console.WriteLine("  [info] " + message);
    }

    public void Warn(string message)
    {
        if (verbose)
            Console.WriteLine("  [warn] " + message);
    }

    public void Error(string message)
    {
        Interlocked.Increment(ref _errors);
        Console.WriteLine("  [ERROR] " + message);
    }

    public void Error(Exception exception, string message)
    {
        Interlocked.Increment(ref _errors);
        Console.WriteLine("  [ERROR] " + message + " " + exception);
    }

    public IZoneLogger CreateForPlayfield(int playfieldId) => this;
}

/// <summary>A connected client that hears nothing and never moves between playfields.</summary>
sealed class DojoSession : IZoneSession
{
    public SessionState State { get; set; } = SessionState.InPlay;
    public Player? Player { get; private set; }
    public void BindPlayer(Player player) => Player = player;
    public void UnbindPlayer() => Player = null;
    public bool TransferToPlayfield(Playfield destination, Vector3 landing) => false;
    public bool TransferToPlayfield(Playfield destination, Vector3 landing, AORebirth.Core.Vector.Quaternion heading) => false;
    public void SendSamePlayfieldRespawnTeleport(Vector3 landing) { }
    public void SendIntrazoneTeleport(Vector3 landing, AORebirth.Core.Vector.Quaternion heading, int destinationKey) { }
    public void Send(byte[] packet) { }
    public void Send(MessageBody body) { }
    public void Send(MessageBody body, int sender, int receiver) { }
    public void SendInitiateCompression() { }
    public void Close() => State = SessionState.Closed;
}

/// <summary>Nothing the dojo does is saved: every write lane drops its batch.</summary>
sealed class NoPersistence : ICharacterCoalesceCommit, IInventoryMutationPersistence, ITradePersistence
{
    public void Persist(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates, int characterId,
        IReadOnlyList<int> uploadedNanoIds, IReadOnlyList<ActiveNanoRecord>? activeNanos, IReadOnlyList<SkillLockRecord>? skillLocks) { }
    public void Persist(InventoryMutationBatch batch) { }
    public void Persist(TradePersistenceBatch batch) { }
}

sealed class NoShops : IShopDao
{
    public IList<ShopVendorData> ListForPlayfield(int playfieldId) => [];
}

/// <summary>No character carries stored items in the dojo.</summary>
sealed class NoInventory : IInventoryRepository
{
    public IReadOnlyList<ItemInstanceRecord> GetCarriedItems(int characterId) => [];
    public IReadOnlyList<ItemInstanceRecord> GetBankItems(int characterId) => [];
    public IReadOnlyList<ItemInstanceRecord> GetContainerItems(int containerInstanceId) => [];
    public int LeaseInstanceIdBlock(int count) => throw new NotSupportedException("The dojo stores no items.");
    public ItemInstanceRecord Insert(ItemInstanceRecord item) => item;
    public void UpdateLocation(int instanceId, int containerType, int containerInstance, int containerPlacement) { }
    public void UpdateLocations(IReadOnlyList<ItemLocationUpdate> locations) { }
    public void PersistNewAndUpdateLocations(IReadOnlyList<ItemInstanceRecord> inserts, IReadOnlyList<ItemLocationUpdate> updates) { }
}

/// <summary>
/// A repository that saves nothing and reads nothing back: every call returns its type's default (empty for lists).
/// The character checkpoint lane writes through these, so the dojo's players save the way live ones do, to nowhere.
/// </summary>
public class NoOpRepository : System.Reflection.DispatchProxy
{
    public static T Create<T>() where T : class => Create<T, NoOpRepository>();

    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        Type type = method!.ReturnType;
        if (type == typeof(void))
            return null;
        if (type.IsGenericType && type.GetGenericArguments() is [Type item]
            && type.IsAssignableFrom(typeof(List<>).MakeGenericType(item)))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(item));
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

sealed class MemoryInstanceIds : IItemInstanceIdAllocator
{
    int _next = 600000;
    public int Allocate() => Interlocked.Increment(ref _next);
}
