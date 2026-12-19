using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Genesis.Contracts;
using LiteNetLib;

namespace Genesis.Transport
{
    public sealed class WireMessage
    {
        public string Type { get; internal set; }
        public string SessionId { get; internal set; }
        public string MatchId { get; internal set; }
        public int LevelInstanceId { get; internal set; }
        public string RequestId { get; internal set; }
        public string Json { get; internal set; }
        internal byte[] Payload;
    }

    public static class Wire
    {
        private const ushort Magic = 0x474e;
        private const int FragmentBytes = 850;
        private const int MaxFragments = 32;
        private const int MaxFrameBytes = 256 * 1024;
        public const byte Channels = 5;
        public const int Mtu = 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] Types =
        {
            "", "JoinHello", "JoinAccepted", "MatchInfo", "SubmitUtterance", "OrderProposal",
            "ConfirmDraft", "CancelDraft", "CancelCommand", "ResumeDialogue", "ResyncRequest",
            "DraftPlan", "ClarificationRequest", "CommandAccepted", "CommandRejected", "CommandApplied",
            "CommandFailed", "WorldEvent", "WorldSnapshot", "SnapshotPart", "Ping", "Pong",
            "PlacementQuery", "PlacementOptions", "Cosmetic", "PreviewTactic", "WorldDeltaPart"
        };

        public static bool Send(NetPeer peer, string type, string session, string match, int level, string request, string json)
        {
            byte[] payload = Utf8.GetBytes(json);
            if (payload.Length > Limit(type))
                return false;
            Packet(peer, type, session, match, level, request, payload, DeliveryMethod.ReliableOrdered);
            return true;
        }

        public static bool SendSnapshot(NetPeer peer, string session, string match, int level, long tick, string json,
            long baselineTick = -1, string baselineJson = null)
        {
            byte[] plain = Utf8.GetBytes(json);
            if (plain.Length > MaxFrameBytes)
                return false;

            byte[] compressed = Compress(plain);
            bool full = true;
            if (baselineJson != null && baselineTick >= 0 && baselineTick < tick)
            {
                byte[] patch = Compress(Difference(Utf8.GetBytes(baselineJson), plain, baselineTick));
                if (patch.Length < compressed.Length)
                {
                    compressed = patch;
                    full = false;
                }
            }

            int count = (compressed.Length + FragmentBytes - 1) / FragmentBytes;
            if (count > MaxFragments)
                return false;

            for (int index = 0; index < count; index++)
            {
                var length = Math.Min(FragmentBytes, compressed.Length - FragmentBytes * index);
                var part = new byte[length + 2];
                part[0] = (byte)index;
                part[1] = (byte)count;
                Buffer.BlockCopy(compressed, FragmentBytes * index, part, 2, length);
                // Multipart frames have their own sequence and commit only after every fragment arrives.
                var method = count == 1 ? DeliveryMethod.Sequenced : DeliveryMethod.Unreliable;
                Packet(peer, full ? "SnapshotPart" : "WorldDeltaPart", session, match, level,
                    tick.ToString(System.Globalization.CultureInfo.InvariantCulture), part, method);
            }
            return full;
        }

        private static byte[] Compress(byte[] bytes)
        {
            using var buffer = new MemoryStream();
            using (var zip = new DeflateStream(buffer, CompressionLevel.Fastest, true))
                zip.Write(bytes, 0, bytes.Length);
            return buffer.ToArray();
        }

        // Both ends keep a complete base. Replacing its differing byte range produces the exact serialized frame.
        private static byte[] Difference(byte[] baseline, byte[] current, long baselineTick)
        {
            int common = Math.Min(baseline.Length, current.Length);
            int prefix = 0;
            while (prefix < common && baseline[prefix] == current[prefix])
                prefix++;
            int suffix = 0;
            while (suffix < common - prefix && baseline[baseline.Length - suffix - 1] == current[current.Length - suffix - 1])
                suffix++;

            using var buffer = new MemoryStream();
            using var patch = new BinaryWriter(buffer, Utf8, true);
            patch.Write(baselineTick);
            patch.Write(prefix);
            patch.Write(suffix);
            patch.Write(current, prefix, current.Length - prefix - suffix);
            return buffer.ToArray();
        }

        internal static bool IsFrame(string type) => type is "SnapshotPart" or "WorldDeltaPart";

        private static void Packet(NetPeer peer, string type, string session, string match, int level, string request, byte[] data, DeliveryMethod method)
        {
            int index = Array.IndexOf(Types, type);
            if (index <= 0)
                throw new ArgumentException("Unknown message type", nameof(type));

            using var stream = new MemoryStream(data.Length + 128);
            using var writer = new BinaryWriter(stream, Utf8, true);
            writer.Write(Magic);
            writer.Write((byte)Protocol.Major);
            writer.Write((byte)index);
            writer.Write(level);
            WriteId(writer, session);
            WriteId(writer, match);
            WriteId(writer, request);
            writer.Write(data.Length);
            writer.Write(data);
            peer.Send(stream.ToArray(), Channel(type), method);
        }

        public static bool TryRead(NetPacketReader reader, out WireMessage message)
        {
            message = null;
            if (reader.AvailableBytes < 15 || reader.AvailableBytes > 24 * 1024 + 256)
                return false;

            try
            {
                using var stream = new MemoryStream(reader.GetRemainingBytes(), false);
                using var input = new BinaryReader(stream, Utf8, true);
                if (input.ReadUInt16() != Magic || input.ReadByte() != Protocol.Major)
                    return false;

                int kind = input.ReadByte();
                if (kind < 1 || kind >= Types.Length)
                    return false;
                string type = Types[kind];
                int level = input.ReadInt32();
                var session = ReadId(input);
                var match = ReadId(input);
                var request = ReadId(input);
                int length = input.ReadInt32();
                if (length < 0 || length > Limit(type) || length != stream.Length - stream.Position)
                    return false;

                byte[] bytes = input.ReadBytes(length);
                message = new WireMessage
                {
                    Type = type,
                    SessionId = session,
                    MatchId = match,
                    LevelInstanceId = level,
                    RequestId = request,
                    Payload = IsFrame(type) ? bytes : null,
                    Json = IsFrame(type) ? null : Utf8.GetString(bytes)
                };
                return true;
            }
            catch (Exception error) when (error is IOException || error is DecoderFallbackException || error is ArgumentException)
            {
                return false;
            }
        }

        private static void WriteId(BinaryWriter writer, string id)
        {
            byte[] bytes = Utf8.GetBytes(id ?? "");
            if (bytes.Length > 64)
                throw new ArgumentException("Message IDs must fit in 64 bytes");
            writer.Write((byte)bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadId(BinaryReader reader)
        {
            int length = reader.ReadByte();
            if (length > 64)
                throw new InvalidDataException("Message identifier too long");
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }

        private static int Limit(string type) => type switch
        {
            "SnapshotPart" or "WorldDeltaPart" => FragmentBytes + 2,
            "MatchInfo" or "PlacementOptions" or "JoinAccepted" => 24 * 1024,
            "DraftPlan" or "OrderProposal" or "PreviewTactic" => 16 * 1024,
            "SubmitUtterance" or "WorldEvent" or "ClarificationRequest" => 4096,
            _ => 2048
        };

        private static byte Channel(string type) => type switch
        {
            "OrderProposal" or "ConfirmDraft" or "CancelCommand" or "CancelDraft" or "SubmitUtterance"
                or "ResumeDialogue" or "CommandAccepted" or "CommandApplied" or "CommandRejected" or "CommandFailed" => 1,
            "DraftPlan" or "ClarificationRequest" or "PreviewTactic" or "PlacementOptions" => 2,
            "SnapshotPart" or "WorldDeltaPart" => 3,
            "WorldEvent" or "Cosmetic" => 4,
            _ => 0
        };

        public sealed class SnapshotAssembler
        {
            private long tick = -1;
            private int level;
            private string type;
            private byte[][] fragments;
            private int received;
            private long baseTick = -1;
            private byte[] baseline;
            public bool NeedsBaseline { get; private set; }

            public WireMessage Add(WireMessage message)
            {
                if (!long.TryParse(message.RequestId, out var nextTick) || nextTick < 0
                    || message.LevelInstanceId < level || (message.LevelInstanceId == level && nextTick < tick)
                    || message.Payload == null || message.Payload.Length < 3)
                    return null;
                int index = message.Payload[0];
                int count = message.Payload[1];
                if (index >= count || count > MaxFragments)
                    return null;

                if (message.LevelInstanceId > level)
                {
                    baseline = null;
                    baseTick = -1;
                }
                if (message.LevelInstanceId > level || nextTick > tick || (NeedsBaseline && message.Type == "SnapshotPart" && type != message.Type))
                {
                    level = message.LevelInstanceId;
                    tick = nextTick;
                    type = message.Type;
                    fragments = new byte[count][];
                    received = 0;
                }

                if (message.Type != type || fragments == null || fragments.Length != count || fragments[index] != null)
                    return null;

                fragments[index] = message.Payload;
                if (++received != count)
                    return null;

                using var compressed = new MemoryStream();
                foreach (var part in fragments)
                    compressed.Write(part, 2, part.Length - 2);
                fragments = null;
                compressed.Position = 0;

                try
                {
                    using var zip = new DeflateStream(compressed, CompressionMode.Decompress);
                    using var plain = new MemoryStream();
                    var buffer = new byte[4096];
                    int read;
                    while ((read = zip.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (plain.Length + read > MaxFrameBytes + 16)
                            return null;
                        plain.Write(buffer, 0, read);
                    }

                    if (type == "WorldDeltaPart")
                    {
                        var restored = ApplyDelta(plain);
                        if (restored == null)
                            return null;
                        message.Json = Utf8.GetString(restored);
                    }
                    else
                    {
                        if (plain.Length > MaxFrameBytes)
                            return null;
                        baseline = plain.ToArray();
                        message.Json = Utf8.GetString(baseline);
                        baseTick = tick;
                        NeedsBaseline = false;
                    }
                    message.Type = "WorldSnapshot";
                    message.Payload = null;
                    return message;
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException || error is DecoderFallbackException)
                {
                    return null;
                }
            }

            private byte[] ApplyDelta(MemoryStream patch)
            {
                if (patch.Length < 16)
                    return null;
                patch.Position = 0;
                using var reader = new BinaryReader(patch, Utf8, true);
                long required = reader.ReadInt64();
                if (required >= tick || required < 0)
                    return null;
                if (baseline == null || required != baseTick)
                {
                    NeedsBaseline = true;
                    return null;
                }

                int prefix = reader.ReadInt32();
                int suffix = reader.ReadInt32();
                int length = (int)(patch.Length - patch.Position);
                if (prefix < 0 || suffix < 0 || (long)prefix + suffix > baseline.Length
                    || (long)prefix + suffix + length > MaxFrameBytes)
                    return null;

                var restored = new byte[prefix + length + suffix];
                Buffer.BlockCopy(baseline, 0, restored, 0, prefix);
                int read = patch.Read(restored, prefix, length);
                if (read != length)
                    return null;
                Buffer.BlockCopy(baseline, baseline.Length - suffix, restored, prefix + length, suffix);
                return restored;
            }
        }
    }
}
