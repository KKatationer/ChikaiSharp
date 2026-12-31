using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using ChikaiSharp.Services;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class MediaCipherTests
{
    private static readonly byte[] Handshake = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] Secret = Enumerable.Range(32, 32).Select(i => (byte)i).ToArray();

    private static byte[] Reference(int direction, byte[] packet, ulong position)
    {
        byte[] context = new byte[21];
        context[0] = context[19] = 1;
        context[1] = (byte)direction;
        Handshake.CopyTo(context, 3);
        var material = HMACSHA256.HashData(Secret, context);
        UInt128 iv = BinaryPrimitives.ReadUInt128LittleEndian(material.AsSpan(16));
        byte[] Derive(byte[] key, ulong index)
        {
            byte[] block = new byte[32];
            Array.Copy(key, block, 16);
            BinaryPrimitives.WriteUInt128LittleEndian(block.AsSpan(16), iv + index * 44910);
            var hash = SHA256.HashData(block);
            for (int i = 0; i < 16; i++)
                hash[i] ^= hash[i + 16];
            return hash[..16];
        }
        var baseKey = Derive(material, 0);
        ulong index = position == 0 ? 0 : (position - 1) / 45000;
        byte[] nonce = new byte[16];
        BinaryPrimitives.WriteUInt128LittleEndian(nonce, iv + position / 16);
        var mac = new GMac(new GcmBlockCipher(new AesEngine()), 32);
        var key = new KeyParameter(index == 0 ? baseKey : Derive(baseKey, index));
        mac.Init(new ParametersWithIV(key, nonce));
        mac.BlockUpdate(packet);
        byte[] tag = new byte[4];
        mac.DoFinal(tag);
        return tag;
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public void TagsMatchOriginalAcrossBoundariesAndReordering(int direction)
    {
        using var cipher = new MediaCipher(direction, Handshake, Secret);
        ulong[] positions = [0, 0, 16, 32, 48, 44992, 45000, 45001, 45001, 45024, 44992, 90000, 90001, 16, uint.MaxValue, 1UL << 32];
        foreach (ulong position in positions)
        {
            var packet = new byte[73];
            BinaryPrimitives.WriteUInt64LittleEndian(packet, position);
            var expected = Reference(direction, packet, position);
            cipher.Mac(packet, position, packet.AsSpan(10, 4));
            CollectionAssert.AreEqual(expected, packet[10..14]);
        }
    }

    [TestMethod]
    public void ConcurrentAuthenticationKeepsPacketsIndependent()
    {
        using var cipher = new MediaCipher(3, Handshake, Secret);
        Parallel.For(0, 512, i =>
        {
            ulong position = (ulong)i * 512;
            var packet = new byte[32 + i];
            var actual = new byte[4];
            cipher.Mac(packet, position, actual);
            CollectionAssert.AreEqual(Reference(3, packet, position), actual);
        });
    }

    [TestMethod]
    public void InvalidDestinationDoesNotPoisonFollowingPackets()
    {
        using var cipher = new MediaCipher(2, Handshake, Secret);
        var tag = new byte[4];
        cipher.Mac(Handshake, 16, tag);
        Assert.ThrowsExactly<ArgumentException>(() => cipher.Mac(Handshake, 32, new byte[3]));
        cipher.Mac(Handshake, 32, tag);
        CollectionAssert.AreEqual(Reference(2, Handshake, 32), tag);
        cipher.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => cipher.Mac(Handshake, 48, tag));
    }

    [TestMethod]
    public void SequentialPacketAllocations()
    {
        using var cipher = new MediaCipher(3, Handshake, Secret);
        var packet = new byte[1200];
        var tag = new byte[4];
        const int count = 10000;
        for (ulong i = 0; i < 500; i++)
            cipher.Mac(packet, i * 1200, tag);
        long start = Stopwatch.GetTimestamp();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (ulong i = 500; i < 500 + count; i++)
            cipher.Mac(packet, i * 1200, tag);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"{bytes / (double)count:F1} bytes/packet, {elapsed:F2} ms for {count} packets");
        Assert.IsTrue(bytes < 1200L * count, "Sequential authentication should allocate less than 1200 bytes per packet.");
        CollectionAssert.AreEqual(Reference(3, packet, 10499 * 1200), tag);
    }
}