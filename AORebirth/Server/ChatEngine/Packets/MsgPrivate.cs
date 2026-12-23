#region License

// Copyright (c) 2005-2014, CellAO Team
//
// All rights reserved.

#endregion

namespace ChatEngine.Packets
{
    using System;

    using AORebirth.Core.Text;

    using ChatEngine.CoreClient;

    /// <summary>
    /// Line flags in a chat line's block (the length-prefixed data after the text). The block is a run of entries, a
    /// tag byte then its data: tag 0 IIISS, tag 1 a text macro BBSS, tag 2 one flags byte. Flag bit 1 makes the client
    /// show the sender's name red with " (GM)", and an ignore does not drop the line.
    /// </summary>
    public static class ChatLineFlags
    {
        /// <summary>The flags entry for a GM's line: tag 2, flags 1.</summary>
        public static byte[] GmEntry => new byte[] { 0x02, 0x01 };

        /// <summary>True when <paramref name="sender"/> is a character with a GM level above 0.</summary>
        public static bool IsGm(Client sender)
        {
            return sender != null && sender.Character != null && sender.Character.CharacterGMLevel > 0;
        }

        /// <summary>
        /// The block a relayed line carries, built from what the sender sent: its tag 0 and tag 1 entries (item and
        /// text macros) are kept, every tag 2 entry (line flags) is dropped, and the server appends the GM entry for a
        /// GM. A block that does not parse as entries is dropped whole. EXPLOIT guard: a client's own flags entry made
        /// any sender's name show red with " (GM)".
        /// </summary>
        public static byte[] SanitizeBlock(byte[] block, int offset, int length, bool gm)
        {
            byte[] kept = ParseKeptEntries(block, offset, length) ?? new byte[0];
            if (!gm)
            {
                return kept;
            }

            byte[] entry = GmEntry;
            byte[] result = new byte[kept.Length + entry.Length];
            Array.Copy(kept, 0, result, 0, kept.Length);
            Array.Copy(entry, 0, result, kept.Length, entry.Length);
            return result;
        }

        /// <summary>The tag 0 and tag 1 entries of the block, in order; null when the block is not a run of known entries.</summary>
        private static byte[] ParseKeptEntries(byte[] block, int offset, int length)
        {
            if (block == null || offset < 0 || length < 0 || offset + length > block.Length)
            {
                return null;
            }

            var kept = new System.Collections.Generic.List<byte>(length);
            int position = offset;
            int end = offset + length;
            while (position < end)
            {
                int start = position;
                byte tag = block[position++];
                switch (tag)
                {
                    case 0:
                        // IIISS: three 32-bit ints then two length-prefixed strings.
                        position += 12;
                        if (!SkipString(block, end, ref position) || !SkipString(block, end, ref position))
                        {
                            return null;
                        }
                        break;
                    case 1:
                        // BBSS: two bytes then two length-prefixed strings.
                        position += 2;
                        if (!SkipString(block, end, ref position) || !SkipString(block, end, ref position))
                        {
                            return null;
                        }
                        break;
                    case 2:
                        // One flags byte: the server decides this one.
                        position += 1;
                        if (position > end)
                        {
                            return null;
                        }
                        continue;
                    default:
                        return null;
                }

                if (position > end)
                {
                    return null;
                }

                int strings = start + 1 + (tag == 0 ? 12 : 2);
                for (int i = start; i < strings; i++)
                {
                    kept.Add(block[i]);
                }

                AddCleanString(block, ref strings, kept);
                AddCleanString(block, ref strings, kept);
            }

            return kept.ToArray();
        }

        /// <summary>
        /// Copies one string already known to fit, its links made safe as in the line itself (<see cref="PlayerText"/>
        /// keeps the length).
        /// </summary>
        private static void AddCleanString(byte[] block, ref int position, System.Collections.Generic.List<byte> kept)
        {
            int length = (block[position] << 8) | block[position + 1];
            kept.Add(block[position]);
            kept.Add(block[position + 1]);
            string text = System.Text.Encoding.Latin1.GetString(block, position + 2, length);
            kept.AddRange(System.Text.Encoding.Latin1.GetBytes(PlayerText.Line(text)));
            position += 2 + length;
        }

        private static bool SkipString(byte[] block, int end, ref int position)
        {
            if (position + 2 > end)
            {
                return false;
            }

            int stringLength = (block[position] << 8) | block[position + 1];
            position += 2 + stringLength;
            return position <= end;
        }
    }

    /// <summary>
    /// EXPLOIT guard: a button in a Lost Eden client panel runs its command, unseen, on the client of whoever presses it,
    /// so a player's panel could have a GM run a GM command. A staff reader gets the line with its panel links broken,
    /// unless staff of at least the reader's GM level sent it.
    /// </summary>
    public static class PanelLinks
    {
        /// <summary>
        /// <paramref name="line"/>, already cleaned with panels kept, as <paramref name="reader"/> may see it: the same
        /// string, or one of the same length with its panel links broken. <paramref name="sender"/> is null when offline.
        /// </summary>
        public static string ForReader(string line, Client sender, Client reader)
        {
            return line == null || line.IndexOf("lepanel:", StringComparison.OrdinalIgnoreCase) < 0 || MayRead(sender, reader)
                ? line
                : PlayerText.Line(line, botMenus: true);
        }

        private static bool MayRead(Client sender, Client reader)
        {
            if (reader?.Character == null)
            {
                return false;
            }

            // Nobody presses a button in a bot; what it passes on is checked again for each of its readers.
            if (reader.IsBot || !IsStaff(reader))
            {
                return true;
            }

            // A staff member's bot may be passing on what a player wrote.
            return sender?.Character != null && !sender.IsBot && IsStaff(sender)
                && sender.Character.Access.GmLevel >= reader.Character.Access.GmLevel;
        }

        /// <summary>A role can give GM commands without a GM level, so any role counts.</summary>
        private static bool IsStaff(Client client)
        {
            return client.Character.Access.GmLevel > 0 || client.Character.Access.Roles.Count > 0;
        }
    }

    /// <summary>
    /// A tell (PrivateMessage, 30): sender, text, then the block. The block's first byte is 00 and the line-flag
    /// entries follow it (<see cref="ChatLineFlags"/>): 00 for anyone, 00 02 01 for a GM.
    /// </summary>
    public static class MsgPrivate
    {
        public static byte[] Create(uint senderId, string message, bool gm = false)
        {
            PacketWriter writer = new PacketWriter((ushort)MessageType.PrivateMessage);
            writer.WriteUInt32(senderId);
            writer.WriteString(message ?? string.Empty);
            writer.WriteUInt16((ushort)(gm ? 3 : 1));
            writer.WriteByte(0x00);
            if (gm)
                writer.WriteBytes(ChatLineFlags.GmEntry);
            return writer.Finish();
        }
    }
}
