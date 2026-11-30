namespace ZoneEngine_New.Core.Network
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Threading;

    using LostEden.Protocol;
    using LostEden.Protocol.GameData;
    using LostEden.Protocol.Messages;

    /// <summary>
    /// Server to client: the Grid's destination window (N3 0x0639474D), sent when a character steps into the Grid's Exit to
    /// Controller. Retail capture 20261130-015420Z: a 1009-count of <see cref="GridDestination"/> rows (playfield, identity,
    /// a 2-byte-length name, two ints), then a byte (0x61) and an identity the client echoes in <see cref="GridSelectedMessage"/>.
    /// The stock protocol names the type but has no reader for it.
    /// </summary>
    public sealed class GridDestinationSelectMessage : N3Message
    {
        /// <summary>The most rows a window carries: a city and the organization's tower fields.</summary>
        public const int MaxDestinations = 64;

        /// <summary>The byte retail sends before the window's identity, in both directions.</summary>
        public const byte WindowMarker = 0x61;

        public GridDestinationSelectMessage()
            : base(N3MessageType.GridDestinationSelect)
        {
            Unknown = 1;
        }

        public List<GridDestination> Destinations { get; set; } = [];

        public byte Marker { get; set; } = WindowMarker;

        /// <summary>The window's identity; the client sends it back with its choice.</summary>
        public Identity Window { get; set; }

        protected override void ReadBody(ref SpanReader reader)
        {
            int count = reader.ReadCount3F1Checked(MaxDestinations);
            var destinations = new List<GridDestination>(Math.Max(count, 0));
            for (int i = 0; i < count && !reader.Failed; i++)
            {
                var destination = new GridDestination { Unknown1 = reader.ReadInt32(), Identity = reader.ReadIdentity() };
                destination.Name = reader.ReadString(reader.ReadUInt16());
                destination.Unknown2 = reader.ReadInt32();
                destination.Unknown3 = reader.ReadInt32();
                destinations.Add(destination);
            }

            Destinations = destinations;
            Marker = reader.ReadByte();
            Window = reader.ReadIdentity();
        }

        protected override void WriteBody(PacketWriter writer)
        {
            if (Destinations.Count > MaxDestinations)
                throw new InvalidOperationException("A Grid window carries at most " + MaxDestinations + " destinations.");
            writer.WriteCount3F1(Destinations.Count);
            foreach (GridDestination destination in Destinations)
            {
                writer.WriteInt32(destination.Unknown1);
                writer.WriteIdentity(destination.Identity);
                byte[] name = Encoding.ASCII.GetBytes(destination.Name ?? string.Empty);
                writer.WriteUInt16((ushort)name.Length);
                writer.WriteBytes(name);
                writer.WriteInt32(destination.Unknown2);
                writer.WriteInt32(destination.Unknown3);
            }

            writer.WriteByte(Marker);
            writer.WriteIdentity(Window);
        }
    }

    /// <summary>
    /// Client to server: the row picked in the Grid's destination window (N3 0x3A322A4A). Retail capture
    /// 20261130-015420Z: the byte and window identity the server sent, the row's index, then the row's playfield and
    /// identity. Index -1 with zeros closes the window (the client sends that right after a choice, too).
    /// </summary>
    public sealed class GridSelectedMessage : N3Message
    {
        /// <summary>The index the client sends when the window closes without a choice.</summary>
        public const int Closed = -1;

        public GridSelectedMessage()
            : base(N3MessageType.GridSelected)
        {
            Unknown = 1;
        }

        public byte Marker { get; set; } = GridDestinationSelectMessage.WindowMarker;

        public Identity Window { get; set; }

        public int Index { get; set; }

        public int Playfield { get; set; }

        public Identity Destination { get; set; }

        protected override void ReadBody(ref SpanReader reader)
        {
            Marker = reader.ReadByte();
            Window = reader.ReadIdentity();
            Index = reader.ReadInt32();
            Playfield = reader.ReadInt32();
            Destination = reader.ReadIdentity();
        }

        protected override void WriteBody(PacketWriter writer)
        {
            writer.WriteByte(Marker);
            writer.WriteIdentity(Window);
            writer.WriteInt32(Index);
            writer.WriteInt32(Playfield);
            writer.WriteIdentity(Destination);
        }
    }

    /// <summary>Registers the Grid window's two messages with the codec (once per process; safe to repeat).</summary>
    public static class GridMessages
    {
        static int _registered;

        public static void Register()
        {
            if (Interlocked.Exchange(ref _registered, 1) != 0)
                return;
            if (!MessageRegistry.HasN3((int)N3MessageType.GridDestinationSelect))
                MessageRegistry.RegisterN3((int)N3MessageType.GridDestinationSelect, () => new GridDestinationSelectMessage());
            if (!MessageRegistry.HasN3((int)N3MessageType.GridSelected))
                MessageRegistry.RegisterN3((int)N3MessageType.GridSelected, () => new GridSelectedMessage());
        }
    }
}
