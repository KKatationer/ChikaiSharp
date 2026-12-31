using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ChikaiSharp.Services;

internal sealed class MediaCipher : IDisposable
{
    private readonly Aes aes = Aes.Create();
    private readonly UInt128 iv;
    private readonly byte[] macBase;
    private readonly Lock gate = new();
    private readonly Lock macGate = new();
    private KeyParameter? macKey;
    private ulong macIndex;
    private GMac? authenticator;
    private ulong lastBlock;
    private bool disposed;

    internal MediaCipher(int index, byte[] handshakeKey, byte[] secret)
    {
        if (handshakeKey.Length != 16 || secret.Length != 32 || index is not (2 or 3))
            throw new ArgumentException("媒体密钥参数无效。");
        Span<byte> context = stackalloc byte[21];
        context.Clear();
        context[0] = context[19] = 1;
        context[1] = (byte)index;
        handshakeKey.CopyTo(context[3..]);
        Span<byte> material = stackalloc byte[32];
        HMACSHA256.HashData(secret, context, material);
        aes.SetKey(material[..16]);
        iv = BinaryPrimitives.ReadUInt128LittleEndian(material[16..]);
        macBase = Derive(material[..16], 0);
        CryptographicOperations.ZeroMemory(material);
    }

    private byte[] Derive(ReadOnlySpan<byte> key, ulong index)
    {
        Span<byte> block = stackalloc byte[32];
        key.CopyTo(block);
        BinaryPrimitives.WriteUInt128LittleEndian(block[16..], iv + index * 44910);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(block, hash);
        for (int i = 0; i < 16; i++)
            hash[i] ^= hash[i + 16];
        var result = hash[..16].ToArray();
        CryptographicOperations.ZeroMemory(block);
        CryptographicOperations.ZeroMemory(hash);
        return result;
    }

    internal void Crypt(Span<byte> data, ulong position)
    {
        Span<byte> counters = stackalloc byte[1536];
        Span<byte> mask = stackalloc byte[1536];
        lock (gate)
        {
            while (!data.IsEmpty)
            {
                int offset = (int)(position % 16);
                int n = Math.Min(data.Length, mask.Length - offset);
                int size = (offset + n + 15) & ~15;
                UInt128 first = iv + position / 16;
                for (int i = 0; i < size; i += 16)
                    BinaryPrimitives.WriteUInt128LittleEndian(counters[i..], first++);
                aes.EncryptEcb(counters[..size], mask, PaddingMode.None);
                for (int i = 0; i < n; i++)
                    data[i] ^= mask[offset + i];
                data = data[n..];
                position += (uint)n;
            }
        }
        CryptographicOperations.ZeroMemory(mask);
    }

    internal void Mac(ReadOnlySpan<byte> packet, ulong position, Span<byte> tag)
    {
        if (tag.Length < 4)
            throw new ArgumentException("认证标签至少需要 4 字节。", nameof(tag));

        ulong index = position == 0 ? 0 : (position - 1) / 45000;
        ulong block = position / 16;
        Span<byte> nonce = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(nonce, iv + block);

        // The wire format uses a 128-bit nonce, not the 96-bit nonce required by AesGcm.
        lock (macGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (macKey == null || macIndex != index)
            {
                var derived = index == 0 ? null : Derive(macBase, index);
                macKey = new KeyParameter(derived ?? macBase);
                if (derived != null)
                    CryptographicOperations.ZeroMemory(derived);
                macIndex = index;
                authenticator = null;
            }

            // Only reuse a completed context for a strictly newer nonce block.
            var cached = block > lastBlock ? authenticator : null;
            var mac = cached ?? new GMac(new GcmBlockCipher(new AesEngine()), 32);
            authenticator = null;
            // A null key retains the existing GCM key schedule, never the previous IV.
            mac.Init(new ParametersWithIV(cached == null ? macKey : null, nonce));
            mac.BlockUpdate(packet);
            mac.DoFinal(tag);
            lastBlock = block;
            authenticator = mac;
        }
    }

    public void Dispose()
    {
        lock (macGate)
        {
            disposed = true;
            authenticator = null;
            macKey = null;
            CryptographicOperations.ZeroMemory(macBase);
        }
        lock (gate)
            aes.Dispose();
    }
}