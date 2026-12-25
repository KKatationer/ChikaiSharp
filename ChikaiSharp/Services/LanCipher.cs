// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace ChikaiSharp.Services;

internal sealed class LanCipher : IDisposable
{
    private readonly Aes aes = Aes.Create();
    private readonly UInt128 iv;
    private readonly byte[] macBase;
    private readonly object gate = new object();

    internal LanCipher(int index, byte[] handshakeKey, byte[] secret)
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
        return hash[..16].ToArray();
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
        ulong index = position == 0 ? 0 : (position - 1) / 45000;
        Span<byte> nonce = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(nonce, iv + position / 16);
        // The wire format uses a 128-bit nonce, not the 96-bit nonce required by AesGcm.
        var mac = new GMac(new GcmBlockCipher(new AesEngine()), 32);
        var key = new KeyParameter(index == 0 ? macBase : Derive(macBase, index));
        mac.Init(new ParametersWithIV(key, nonce.ToArray()));
        mac.BlockUpdate(packet);
        mac.DoFinal(tag);
    }

    public void Dispose()
    {
        aes.Dispose();
        CryptographicOperations.ZeroMemory(macBase);
    }
}
