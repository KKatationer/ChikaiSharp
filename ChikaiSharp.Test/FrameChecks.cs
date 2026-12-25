using System.Buffers.Binary;
using System.Numerics;
using ChikaiSharp.Services;
using Result = ChikaiSharp.Services.VideoPacketReceiver.Result;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class FrameChecks
{
    // Native encoder output for the source pattern below, one 64-byte parity unit per line.
    private static readonly (int Sources, int Parity, string Hex)[] ParityVectors =
    [
        (
            1,
            1,
            "00034A6F94B9DE03284D7297BCE1062B50759ABFE4092E53789DC2E70C31567BA0C5EA0F34597EA3C8ED12375C81A6CBF0153A5F84A9CEF3183D6287AC000000"
        ),
        (
            3,
            2,
            "003F639686FC6E229B245123C0C6EBDFE916EC71FAA00AAD04AB86B49CB264407EC17B258EC48D706BEACB1E4D88FDE76F451DA142DA67F70C9031CD56000000"
                + "005294DECB8A9EFD2E1A5B5905F721F133D5272D785064ECC4A988FADFE6301B320684AE695165173540ADA6E81A9BB8C2D716357C67B15108E0D57D64000000"
        ),
        (
            5,
            3,
            "0095B7A79088E432875C7782ACCFFDCED000A9E35AC22F99903D135038EFADD9039F7B2E7A9A0DB005DA786576300F1EFD496A3EE8590C87AEE4A59964000000"
                + "00346DEA071361BB608656D9287AF6C011216D664957D3B1FB96EAB197D8225B194305D1EBDAABF3EA38448B741D0482E77F1AC03457E50B904651DB56000000"
                + "009B07525B9A740003B96024EEF4CC3C807806F27B8F4EBF0353A0E7A2EE7B3C94B0C56061C36872C5D301C35E945FFB8AC778DF5A88A34EED3B2A11AC000000"
        ),
        (
            6,
            4,
            "003ABEA4AB514933B30007C2558E68CD37BB655BA901C6B2C9D7E0E6010937B713C841F4640765EAF69A015A963C8DBC29B987BF57E03F099A9EF6FE2B000000"
                + "00CC8AAB9FFA972A945ABA8990A012303BBA3A16A7DA3591D434ECA9FA5B5270D2131AA25892B7AF5E2E8B19CFD48CD94B1285184BE8D21255AFC8CFD7000000"
                + "000832789D8EFD3666100FF3328B4B45FE41774BB15A8E8B40AE2CEA4403AF63B3D16E35D360BFDA6ABF6609E8E69DF7F680A86D2D6200C9C0834F0832000000"
                + "007B9FC84E389BF6FDA7899585398A281C33BBF04A6A6463FFA0CE723D18172A9CDE5C11C90CF2B36D27F34C5176D5C21ED523F653A3912123665EC8EA000000"
        ),
    ];

    [TestMethod]
    public void FrameAssemblyMatchesReferenceParity()
    {
        const int size = 64,
            stride = 80;
        int passed = 0;
        foreach (var (sources, parity, hex) in ParityVectors)
        {
            int slots = sources + parity;
            byte[] coded = new byte[slots * size];
            int[] lengths = new int[slots];
            var expected = new List<byte>();
            for (int i = 0; i < slots; i++)
            {
                lengths[i] = size;
                if (i >= sources)
                    continue;
                int padding = (i * 11 + 3) % 32;
                lengths[i] -= padding;
                var unit = coded.AsSpan(i * size, size);
                BinaryPrimitives.WriteUInt16BigEndian(unit, (ushort)padding);
                for (int j = 2; j < lengths[i]; j++)
                {
                    unit[j] = (byte)(i * 73 + j * 37);
                    expected.Add(unit[j]);
                }
            }
            if (hex.Length != 2 * parity * size)
                throw new InvalidOperationException($"Invalid parity vector length for {sources}+{parity}");
            Convert.FromHexString(hex).CopyTo(coded, sources * size);
            byte[] payload = expected.ToArray();
            for (int mask = 0; mask < (1 << slots); mask++)
            {
                var receiver = new VideoPacketReceiver();
                byte[] buffer = new byte[slots * stride];
                Array.Fill(buffer, (byte)0xcc);
                int[] present = (int[])lengths.Clone();
                for (int i = slots - 1; i >= 0; i--)
                {
                    if ((mask & (1 << i)) != 0)
                        present[i] = 0;
                    else
                    {
                        var unit = coded.AsSpan(i * size, lengths[i]);
                        unit.CopyTo(buffer.AsSpan(i * stride));
                        receiver.Push(1, 0, i, slots, parity, unit, out _, out _);
                    }
                }
                int bytes = VideoFrameAssembler.Assemble(buffer, present, sources, size, stride, out int restored);
                bool possible = BitOperations.PopCount((uint)mask) <= parity;
                int missing = BitOperations.PopCount((uint)mask & ((1u << sources) - 1));
                if (
                    possible
                        ? restored != missing || !buffer.AsSpan(0, bytes).SequenceEqual(payload)
                        : bytes != 0 || restored != 0
                )
                    throw new InvalidOperationException($"Assembly mismatch {sources}+{parity}, mask={mask}");
                if (
                    receiver.Invalid != 0
                    || receiver.Failures != 0
                    || receiver.Frames != (possible ? 1 : 0)
                    || (
                        possible
                        && !receiver.Buffer.AsSpan(0, receiver.FrameLength).SequenceEqual(payload)
                    )
                )
                    throw new InvalidOperationException($"Packet mismatch {sources}+{parity}, mask={mask}");
                passed++;
            }
        }
        byte[] invalid = new byte[128];
        Array.Fill(invalid, (byte)0xff);
        if (
            VideoFrameAssembler.Assemble(invalid, [0, 64], 1, 64, 64, out _) != 0
            || VideoFrameAssembler.Assemble(invalid, [65, 0], 1, 64, 64, out _) != 0
            || VideoFrameAssembler.Assemble(invalid, [64, 0], 1, 64, 80, out _) != 0
            || VideoFrameAssembler.Assemble(invalid, [1, 0], 1, 64, 64, out _) != 0
        )
            throw new InvalidOperationException("Accepted invalid video slot or padding");
        Console.WriteLine($"PASS {passed} erasure patterns against native parity and 4 malformed inputs");
        CheckSequence();
        if (
            !LiveVideoProbe.HasIdr([0, 0, 1, 0x65])
            || !LiveVideoProbe.HasIdr([0, 0, 1, 0x67, 0, 0, 0, 1, 0x25])
            || LiveVideoProbe.HasIdr([0, 0, 1, 0x41, 0, 0, 3, 1, 0x65])
            || LiveVideoProbe.HasIdr([0, 0, 1])
        )
            throw new InvalidOperationException("Incorrect H.264 IDR identification");
        Console.WriteLine("PASS Annex B IDR checks");
        Assert.AreEqual(1316, passed);
    }

    private static void CheckSequence()
    {
        var receiver = new VideoPacketReceiver();
        byte[] a = [0, 0, 1, 2],
            b = [0, 1, 3];
        if (
            receiver.Push(65535, 0, 1, 2, 0, b, out _, out _) != Result.Pending
            || receiver.Push(65535, 0, 1, 2, 0, b, out _, out _) != Result.Ignored
            || receiver.Push(65535, 0, 0, 2, 0, a, out _, out _) != Result.Ready
            || !receiver
                .Buffer.AsSpan(0, receiver.FrameLength)
                .SequenceEqual(new byte[] { 1, 2, 3 })
            || receiver.Buffer.AsSpan(receiver.FrameLength, 64).ContainsAnyExcept((byte)0)
        )
            throw new InvalidOperationException("Out-of-order frame or padding mismatch");
        if (
            receiver.Push(0, 1, 0, 3, 1, a, out int received, out int lost) != Result.Pending
            || received != 2
            || lost != 0
            || receiver.Push(65535, 0, 0, 2, 0, a, out _, out _) != Result.Ignored
            || receiver.Push(32768, 1, 1, 3, 1, b, out _, out _) != Result.Ignored
            || receiver.Push(0, 1, 1, 3, 1, b, out _, out _) != Result.Ready
            || receiver.Push(0, 1, 2, 3, 1, a, out _, out _) != Result.Ignored
            || receiver.Duplicates != 1
            || receiver.Late != 2
            || receiver.Frames != 2
        )
            throw new InvalidOperationException("Sequence wrap or late packet mismatch");
        if (
            receiver.Push(1, 1, 0, 2, 0, a, out received, out lost) != Result.Pending
            || received != 3
            || lost != 0
            || receiver.Push(1, 1, 1, 3, 0, b, out _, out _) != Result.Ignored
            || receiver.Push(1, 0, 1, 2, 0, b, out _, out _) != Result.Ignored
            || receiver.Push(1, 1, 1, 2, 0, [0, 0, 3], out _, out _) != Result.Ignored
            || receiver.Push(2, 1, 0, 1, 0, a, out received, out lost) != Result.Ready
            || received != 1
            || lost != 1
            || receiver.Failures != 1
            || receiver.Invalid != 3
        )
            throw new InvalidOperationException("Inconsistent packet or incomplete generation mismatch");
        Console.WriteLine("PASS reorder, duplicates, wrap, late parity, profile, gaps and padding");
    }
}
