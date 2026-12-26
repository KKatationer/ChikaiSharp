using System.Runtime.InteropServices;
using ChikaiSharp.Services;

namespace ChikaiSharp.Test;

[TestClass]
public sealed class HapticLayoutTests
{
    [TestMethod]
    public void PreservesDirectionThroughEveryPacketOffset()
    {
        // Eight 60-sample packets span exactly fifteen 32-sample blocks.
        var decoder = new HapticLayout();
        var input = new short[9 * 60];
        var expected = new short[input.Length];
        for (int block = 0; block < 15; block++)
        {
            int start = block * 32;
            short right = block % 2 == 0 ? short.MaxValue : short.MinValue;
            input[start + 16] = right;
            for (int i = 0; i < 16; i++)
            {
                short left = (short)(start + i + 1);
                input[start + i] = left;
                expected[start + 32 + 2 * i] = left;
                expected[start + 32 + 2 * i + 1] = right;
            }
        }

        // The silent ninth packet drains the last block and must not repeat it.
        for (ushort frame = 1; frame <= 9; frame++)
        {
            int offset = (frame - 1) * 60;
            var decoded = decoder.Decode(frame, MemoryMarshal.AsBytes(input.AsSpan(offset, 60)), frame * 10);
            var actual = MemoryMarshal.Cast<byte, short>(decoded);
            Assert.IsTrue(actual.SequenceEqual(expected.AsSpan(offset, 60)), $"Unexpected haptic samples in frame {frame}.");
        }
    }

    [TestMethod]
    public void KeepsDenseSamplesAndHoldsOnlySingleValuesAcrossPackets()
    {
        var decoder = new HapticLayout();
        var input = new short[120];
        input[0] = -1200;
        input[48] = short.MaxValue;
        for (int i = 0; i < 16; i++)
        {
            input[16 + i] = (short)(100 + i);
            input[32 + i] = (short)(200 + i);
        }

        var result = new short[120];
        for (ushort frame = 1; frame <= 2; frame++)
        {
            int offset = (frame - 1) * 60;
            var decoded = decoder.Decode(frame, MemoryMarshal.AsBytes(input.AsSpan(offset, 60)), frame * 10);
            Assert.AreEqual(120, decoded.Length);
            MemoryMarshal.Cast<byte, short>(decoded).CopyTo(result.AsSpan(offset));
        }
        Assert.IsFalse(result.AsSpan(0, 32).ContainsAnyExcept((short)0));
        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual((short)-1200, result[32 + 2 * i]);
            Assert.AreEqual((short)(100 + i), result[33 + 2 * i]);
            Assert.AreEqual((short)(200 + i), result[64 + 2 * i]);
            Assert.AreEqual(short.MaxValue, result[65 + 2 * i]);
        }
    }

    [TestMethod]
    public void IncompleteBlockAfterLossDoesNotStretchImpulse()
    {
        var decoder = new HapticLayout();
        var input = new short[60];
        Array.Fill(input, (short)123);
        decoder.Decode(1, MemoryMarshal.AsBytes(input.AsSpan()), 0);
        Array.Clear(input);
        // Frame 5 starts at slot 16, so the first right run is missing its left partner.
        input[0] = 800;
        var output = MemoryMarshal.Cast<byte, short>(decoder.Decode(5, MemoryMarshal.AsBytes(input.AsSpan()), 40));
        Assert.AreEqual((short)800, output[17]);
        Assert.IsFalse(output[..17].ContainsAnyExcept((short)0));
        Assert.IsFalse(output[18..].ContainsAnyExcept((short)0));
    }

    [TestMethod]
    public void PauseAndResetDiscardPreviouslyBufferedSamples()
    {
        var decoder = new HapticLayout();
        var data = new byte[120];
        Array.Fill(data, (byte)1);
        decoder.Decode(1, data, 0);
        Assert.IsFalse(decoder.Decode(2, new byte[120], 500).ContainsAnyExcept((byte)0));
        decoder.Decode(3, data, 510);
        decoder.Reset();
        Assert.IsFalse(decoder.Decode(4, new byte[120], 520).ContainsAnyExcept((byte)0));
    }

    [TestMethod]
    public void RedundantFrameRestoresRunAcrossSequenceWrapExactlyOnce()
    {
        var output = new List<short[]>();
        var units = new AudioUnits(true, data => output.Add(MemoryMarshal.Cast<byte, short>(data).ToArray()));
        units.Receive(new byte[120], (65535 << 16) | 0x7801);
        // Frame 0 starts at slot 4. Its copy follows the 60 new samples of frame 1.
        var packet = new short[120];
        packet[60 + 12] = -900;
        units.Receive(MemoryMarshal.AsBytes(packet.AsSpan()), (1 << 16) | 0x7811);
        units.Receive(new byte[120], 0x7801);
        Assert.AreEqual(3, output.Count);
        for (int i = 0; i < 16; i++)
        {
            Assert.AreEqual((short)0, output[1][28 + 2 * i]);
            Assert.AreEqual((short)-900, output[1][29 + 2 * i]);
        }
    }
}
