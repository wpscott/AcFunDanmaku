using AcFunDanmu.Im.Basic;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AcFunDanmu
{
    public static class ClientUtils
    {
        private const int HEADER_OFFSET = 12;
        private const int IV_LENGTH = 16;
        private const int AesBlockSize = 16;

        /// <summary>Upper bound on a decompressed push payload, so a hostile frame cannot exhaust memory.</summary>
        private const int MaxDecompressedBytes = 8 * 1024 * 1024;

        /// <summary>Guards the shared <see cref="Aes"/>; see <see cref="GetAes"/>.</summary>
        private static readonly object AesGate = new();

        private static Aes? _cachedAes;
        private static byte[]? _cachedKey;

        /// <summary>Length of the 12-byte frame header (magic, version, header length, payload length).</summary>
        public const int FrameHeaderLength = HEADER_OFFSET;

        /// <summary>
        /// The first four bytes of every frame: magic 0xABCD followed by version 1.
        /// Big-endian on the wire, verified against AcFun's own ImSdk (whose <c>DataView</c> calls default to
        /// big-endian) and against the captured frame in <c>17912421.har</c>: <c>AB CD 00 01</c>.
        /// </summary>
        public const uint FrameMagic = 0xABCD0001;

        private const int HMAC_SHA256_SIZE = 32;

        private const int NONCE_SIZE = sizeof(long);

        internal const string KuaishouZt = "https://api.kuaishouzt.com";
        internal const string AuthorAuth = "/rest/zt/live/authorAuth";
        internal const string LiveConfig = "/rest/zt/live/web/obs/config";
        internal const string LiveStatus = "/rest/zt/live/web/obs/status";
        internal const string StartPush = "/rest/zt/live/startPush";
        internal const string StopPush = "/rest/zt/live/stopPush";
        internal const string GiftAll = "/rest/zt/live/gift/all";

        private static readonly SortedList<string, string> QueryDict = new()
        {
            { "appver", "1.9.0.200" },
            { "sys", "PC_10" },
            { "kpn", "ACFUN_APP.LIVE_MATE" },
            { "kpf", "WINDOWS_PC" },
            { "subBiz", "mainApp" }
        };

        /// <summary>The signed query string. Materialised once: the source dictionary never changes.</summary>
        internal static readonly string Query =
            string.Join("&", QueryDict.Select(query => $"{query.Key}={query.Value}"));
        private static int Copy<T>(ReadOnlySpan<T> source, Span<T> target, int offset)
        {
            source.CopyTo(target.Slice(offset, source.Length));
            return offset + source.Length;
        }

        /// <summary>
        /// Returns the shared <see cref="Aes"/> for <paramref name="key"/>, rebuilding it when the key changes.
        /// </summary>
        /// <remarks>
        /// <see cref="Aes"/> instances are not thread safe, so every caller must hold <see cref="AesGate"/> for the
        /// duration of the operation. A session uses at most two keys (the service token for the handshake and
        /// register, the session key afterwards), so in steady state this avoids constructing an AES provider per
        /// frame.
        /// </remarks>
        private static Aes GetAes(byte[] key)
        {
            if (_cachedAes != null && _cachedKey != null && _cachedKey.AsSpan().SequenceEqual(key))
                return _cachedAes;

            _cachedAes?.Dispose();
            _cachedAes = Aes.Create();
            _cachedAes.Key = key;
            _cachedKey = key;

            return _cachedAes;
        }

        /// <summary>Frames and encrypts one message. The caller owns the returned buffer.</summary>
        /// <remarks>
        /// Takes <see cref="IMessage"/> rather than a concrete type so the same framing can produce an inbound
        /// fixture in tests as well as an outbound request.
        /// </remarks>
        public static byte[] EncodeFrame(PacketHeader header, IMessage body, byte[]? key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key), "An encryption key is required to encode a frame.");

            var headerBytes = header.ToByteArray();
            var plain = body.ToByteArray();

            // PKCS#7 always appends padding, so the ciphertext is the next whole block after the plaintext.
            var cipherLength = (plain.Length / AesBlockSize + 1) * AesBlockSize;
            var payloadOffset = HEADER_OFFSET + headerBytes.Length;

            var data = new byte[payloadOffset + IV_LENGTH + cipherLength];
            BinaryPrimitives.WriteUInt32BigEndian(data, FrameMagic);
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4), headerBytes.Length);
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(8), IV_LENGTH + cipherLength);

            headerBytes.CopyTo(data, HEADER_OFFSET);

            // A fresh IV per frame, as the vendor's own encryption helper does.
            var iv = data.AsSpan(payloadOffset, IV_LENGTH);
            RandomNumberGenerator.Fill(iv);

            int written;
            lock (AesGate)
            {
                written = GetAes(key).EncryptCbc(plain, iv, data.AsSpan(payloadOffset + IV_LENGTH),
                    PaddingMode.PKCS7);
            }

            if (written != cipherLength)
                throw new InvalidOperationException($"AES-CBC wrote {written} bytes, expected {cipherLength}.");

            return data;
        }

#if DEBUG
        private static void Dump(ReadOnlySpan<byte> data)
        {
            for (var i = 0; i < data.Length; i++)
            {
                Console.Write(data[i].ToString("X2"));
                if ((i & 1) == 1) Console.Write(" ");

                if ((i & 15) == 15) Console.WriteLine();
            }

            Console.WriteLine();
        }
#endif
        public static T? Decode<T>(MessageParser<T> parser, Span<byte> bytes, string securityKey,
            in byte[] sessionKey, out PacketHeader header) where T : class, IMessage<T> =>
            Decode(parser, bytes, Convert.FromBase64String(securityKey), sessionKey, out header);
        public static T? Decode<T>(MessageParser<T> parser, Span<byte> bytes, byte[] securityKey,
            in string sessionKey, out PacketHeader header) where T : class, IMessage<T> =>
            Decode(parser, bytes, securityKey, Convert.FromBase64String(sessionKey), out header);
        public static T? Decode<T>(MessageParser<T> parser, Span<byte> bytes, string securityKey,
            in string sessionKey, out PacketHeader header) where T : class, IMessage<T> =>
            Decode(parser, bytes, Convert.FromBase64String(securityKey), Convert.FromBase64String(sessionKey),
                out header);
        public static T? Decode<T>(MessageParser<T> parser, Span<byte> bytes, byte[]? securityKey,
            in byte[]? sessionKey, out PacketHeader header) where T : class, IMessage<T>

        {
            header = null!; // only assigned once the frame validates; callers see null only with a null return

            if (bytes.Length < HEADER_OFFSET)
            {
                Client.Logger.LogError("Frame is shorter than the {HeaderOffset}-byte frame header: {Length} bytes",
                    HEADER_OFFSET, bytes.Length);
                return null;
            }

            var magic = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            if (magic != FrameMagic)
            {
                Client.Logger.LogError("Unexpected frame magic 0x{Magic:X8}, expected 0x{Expected:X8}", magic,
                    FrameMagic);
                return null;
            }

            var headerLength = BinaryPrimitives.ReadInt32BigEndian(bytes[4..]);
            var payloadLength = BinaryPrimitives.ReadInt32BigEndian(bytes[8..]);

            if (headerLength < 0 || payloadLength < 0)
            {
                Client.Logger.LogError("Negative frame length: header {HeaderLength}, payload {PayloadLength}",
                    headerLength, payloadLength);
                return null;
            }

            var frameLength = (long)HEADER_OFFSET + headerLength + payloadLength;
            if (frameLength > bytes.Length)
            {
                Client.Logger.LogError(
                    "Frame declares more data than it carries: header {HeaderLength}, payload {PayloadLength}, frame {FrameLength}",
                    headerLength, payloadLength, bytes.Length);
                return null;
            }

            if (frameLength < bytes.Length)
                Client.Logger.LogDebug("Frame carries {Trailing} trailing bytes",
                    bytes.Length - frameLength);

            header = PacketHeader.Parser.ParseFrom(bytes.Slice(HEADER_OFFSET, headerLength));

            if (securityKey == null && sessionKey == null)
            {
                Client.Logger.LogCritical("securityKey and sessionKey are null");
                return null;
            }

            var framePayload = bytes.Slice(HEADER_OFFSET + headerLength, payloadLength);

            ReadOnlySpan<byte> payload;
            if (header.EncryptionMode == PacketHeader.Types.EncryptionMode.KEncryptionNone)
            {
                payload = framePayload;
            }
            else
            {
                var key = header.EncryptionMode == PacketHeader.Types.EncryptionMode.KEncryptionServiceToken
                    ? securityKey
                    : sessionKey;

                if (key == null)
                {
                    Client.Logger.LogCritical("No key for encryption mode {Mode}", header.EncryptionMode);
                    return null;
                }

                if (!TryDecrypt(key, framePayload, out var plain, out var written))
                {
                    Client.Logger.LogError("Could not decrypt a {Length}-byte payload", framePayload.Length);
                    return null;
                }

                payload = plain.AsSpan(0, written);
            }

            if ((uint)payload.Length == header.DecodedPayloadLen) return parser.ParseFrom(payload);

            Client.Logger.LogError("Decoded payload length mismatch: decoded {Decoded}, header declares {Declared}",
                payload.Length, header.DecodedPayloadLen);
            return null;
        }

        /// <summary>
        /// Decrypts one IV-prefixed AES-CBC payload into a fresh buffer.
        /// </summary>
        /// <remarks>
        /// Allocates the plaintext once and decrypts into it, so a frame costs one buffer rather than a copy of
        /// the ciphertext plus a copy of the result.
        /// </remarks>
        private static bool TryDecrypt(byte[] key, ReadOnlySpan<byte> payload, out byte[] plain, out int written)
        {
            plain = [];
            written = 0;

            if (payload.Length <= IV_LENGTH)
            {
                Client.Logger.LogError("Encrypted payload too short to carry an IV: {Length} bytes", payload.Length);
                return false;
            }

            plain = new byte[payload.Length - IV_LENGTH];

            try
            {
                int decrypted;
                lock (AesGate)
                {
                    decrypted = GetAes(key).DecryptCbc(payload[IV_LENGTH..], payload[..IV_LENGTH], plain,
                        PaddingMode.PKCS7);
                }

                written = decrypted;
                return true;
            }
            catch (CryptographicException ex)
            {
                Client.Logger.LogError(ex, "AES-CBC decryption failed");
                plain = [];
                written = 0;
                return false;
            }
        }

        /// <summary>Decompresses a gzip push payload, refusing to inflate beyond <see cref="MaxDecompressedBytes"/>.</summary>
        public static ByteString Decompress(ByteString payload)
        {
            using var input = new MemoryStream(payload.ToByteArray());
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();

            // A few kilobytes of compressed data can inflate to gigabytes; cap it and stream through a pooled
            // buffer instead of letting CopyTo grow an unbounded MemoryStream.
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxDecompressedBytes)
                        throw new InvalidDataException(
                            $"Decompressed payload exceeds the {MaxDecompressedBytes}-byte limit.");

                    output.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            output.Position = 0;

            return ByteString.FromStream(output);
        }
        // `in` on Nonce is deliberate: the body takes the address of its fixed buffer, which only compiles
        // against a readonly reference. Every other `in` in the library was removed.
        private static unsafe string Sign(string uri, byte[] key, in Nonce nonce,
            in IEnumerable<KeyValuePair<string, string>>? extra = null)

        {
            using var hmac = new HMACSHA256(key);
            var query =
                extra == null
                    ? Query
                    : string.Join("&",
                        QueryDict
                            .Concat(extra)
                            .OrderBy(query => query.Key)
                            .Select(query => $"{query.Key}={query.Value}")
                    );

            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"POST&{uri}&{query}&{nonce.Result}"));

            Span<byte> sign = stackalloc byte[NONCE_SIZE + hash.Length];

            fixed (byte* pData = nonce.Data)
            {
                if (BitConverter.IsLittleEndian)
                {
                    sign[0] = *(pData + 7);
                    sign[1] = *(pData + 6);
                    sign[2] = *(pData + 5);
                    sign[3] = *(pData + 4);
                    sign[4] = *(pData + 3);
                    sign[5] = *(pData + 2);
                    sign[6] = *(pData + 1);
                    sign[7] = *(pData + 0);
                }
                else
                {
                    sign[0] = *(pData + 0);
                    sign[1] = *(pData + 1);
                    sign[2] = *(pData + 2);
                    sign[3] = *(pData + 3);
                    sign[4] = *(pData + 4);
                    sign[5] = *(pData + 5);
                    sign[6] = *(pData + 6);
                    sign[7] = *(pData + 7);
                }
            }

            for (var i = 0; i < HMAC_SHA256_SIZE; i += 8)
            {
                sign[NONCE_SIZE + i + 0] = hash[i + 0];
                sign[NONCE_SIZE + i + 1] = hash[i + 1];
                sign[NONCE_SIZE + i + 2] = hash[i + 2];
                sign[NONCE_SIZE + i + 3] = hash[i + 3];
                sign[NONCE_SIZE + i + 4] = hash[i + 4];
                sign[NONCE_SIZE + i + 5] = hash[i + 5];
                sign[NONCE_SIZE + i + 6] = hash[i + 6];
                sign[NONCE_SIZE + i + 7] = hash[i + 7];
            }

            return ToBase64Url(sign);
        }
        private static unsafe string Sign(string url, byte[] key, long nonce,
            in IEnumerable<KeyValuePair<string, string>>? extra = null)

        {
            return Sign(url, key, Unsafe.As<long, Nonce>(ref nonce), extra);
        }
        internal static string Sign(string url, byte[] key,
            in IEnumerable<KeyValuePair<string, string>>? extra = null) =>
            Sign(url, key, GenerateNonce(), extra);
        private static unsafe Nonce GenerateNonce()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

            using var generator = RandomNumberGenerator.Create();
            var bytes = new byte[4];
            generator.GetNonZeroBytes(bytes);

            fixed (byte* pByte = bytes)
            {
                var nonce = new Nonce
                {
                    Result = now
                };
                nonce.Random[0] = *(pByte + 0);
                nonce.Random[1] = *(pByte + 1);
                nonce.Random[2] = *(pByte + 2);
                nonce.Random[3] = *(pByte + 3);
                return nonce;
            }
        }
        private static byte[] FromBase64Url(string text)
        {
            var temp = text.Replace('-', '+').Replace('_', '/');
            var rem = 4 - (temp.Length & 3);
            return Convert.FromBase64String(rem == 4 ? temp : temp.PadRight(temp.Length + rem, '='));
        }
        private static string ToBase64Url(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);

        [StructLayout(LayoutKind.Explicit, Pack = NONCE_SIZE, Size = NONCE_SIZE)]
        private unsafe struct Nonce
        {
            [FieldOffset(0)] public long Result;
            [FieldOffset(4)] public fixed byte Random[NONCE_SIZE >> 1];
            [FieldOffset(0)] public fixed byte Data[NONCE_SIZE];
        }
    }
}
