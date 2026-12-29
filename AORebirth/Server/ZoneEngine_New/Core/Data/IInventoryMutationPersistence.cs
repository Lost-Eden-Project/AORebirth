namespace ZoneEngine_New.Core.Data
{
    using System.Collections.Generic;

    public readonly record struct ItemStackUpdate(int InstanceId, int ExpectedCount, int FinalCount);

    public readonly record struct ItemQualityUpdate(int InstanceId, int ExpectedQuality, int FinalQuality);

    public sealed record InventoryMutationBatch(int CharacterId,
        IReadOnlyList<ItemInstanceRecord> Inserts, IReadOnlyList<ItemLocationUpdate> Locations,
        IReadOnlyList<ItemStackUpdate> Stacks, IReadOnlyList<int> UploadedNanoIds)
    {
        public IReadOnlyList<ItemInstanceRecord> ExpectedSources { get; init; } = [];
        public IReadOnlyList<StatRecord> FinalStats { get; init; } = [];
        public IReadOnlyList<int> EmptyContainersBeforeRetire { get; init; } = [];
        public IReadOnlyList<ItemQualityUpdate> Qualities { get; init; } = [];
        /// <summary>A player shop change stored in the same transaction (null when none).</summary>
        public PlayerShopWrite? PlayerShop { get; init; }
        /// <summary>A mail change stored in the same transaction (null when none).</summary>
        public AORebirth.Interfaces.Persistence.Characters.MailMutationData? Mail { get; init; }
        /// <summary>An NPC's timed flag stored in the same transaction (null when none).</summary>
        public AORebirth.Interfaces.Persistence.Characters.NpcFlagData? NpcFlag { get; init; }
    }

    public interface IInventoryMutationPersistence
    {
        void Persist(InventoryMutationBatch batch);
    }
}
