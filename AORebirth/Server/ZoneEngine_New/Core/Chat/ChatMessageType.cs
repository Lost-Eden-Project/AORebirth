namespace ZoneEngine_New.Core.Chat
{
    /// <summary>
    /// How far a line of vicinity chat carries: the chat server's vicinity message type byte, which also picks the
    /// range the relay resolves it against.
    /// </summary>
    public enum ChatMessageType : byte
    {
        Say = 0x00,

        Whisper = 0x01,

        Shout = 0x02,

        /// <summary>
        /// Mood byte 3: the client prints the line as "&lt;sender name&gt; &lt;text&gt;" in the emote colour (GUI.dll
        /// ChatGUIModule_c::HandleVicinityMessage). NPC scripts' Say with Type "Emote"; it carries as far as a Say.
        /// </summary>
        Emote = 0x03
    }
}
