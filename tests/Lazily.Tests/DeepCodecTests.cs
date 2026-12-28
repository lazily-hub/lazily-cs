using System.Text.Json;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// Frames a peer controls, nested or chained <see cref="Deep"/> levels: no
/// walk may use a call per level — a stack overflow ends the process, so a regression here aborts the
/// whole test run — and none may cost a pass over the input per level.
/// </summary>
public sealed class DeepCodecTests
{
    private const int Deep = 100_000;

    // -- Codecs: nesting past the library's 64 levels is a JsonException --------------------------------

    [Fact]
    public void NestedFramesAreRefused()
    {
        var arrays = Enumerable.Repeat((byte)0x91, Deep).Append((byte)5).ToArray();
        var maps = Enumerable.Repeat<byte[]>([0x81, 0xa1, 0x61], Deep).SelectMany(entry => entry).Append((byte)5).ToArray();
        byte[][] frames =
        [
            arrays, maps, arrays[..^1], maps[..^1], [0x81, .. arrays, 5],
            [0x81, 0xad, .. "ResyncRequest"u8, 0x82, 0xa1, (byte)'x', .. arrays, 0xaa, .. "from_epoch"u8, 9],
        ];
        foreach (var frame in frames) Assert.ThrowsAny<JsonException>(() => MsgPackWire.Deserialize(frame));

        var open = new string('[', Deep);
        var openObjects = string.Concat(Enumerable.Repeat("{\"a\":", Deep));
        string[] texts =
        [
            open, open + new string(']', Deep), openObjects, openObjects + "1" + new string('}', Deep),
            "{\"ResyncRequest\":{\"x\":" + open + new string(']', Deep) + ",\"from_epoch\":9}}",
        ];
        foreach (var text in texts) Assert.ThrowsAny<JsonException>(() => IpcWire.Deserialize(text));
    }

    [Fact]
    public void AMsgPackLengthPastTheFrameReservesNothing()
    {
        var lengths = new List<byte[]>();
        foreach (var tag in new byte[] { 0xdf, 0xdd, 0xdb, 0xc6 })
        {
            foreach (var high in new byte[] { 0x7f, 0xff }) lengths.Add([tag, high, 0xff, 0xff, 0xff]);
        }

        lengths.Add([.. Enumerable.Range(0, 3 * Deep).Select(i => i % 3 == 0 ? (byte)0xdc : (byte)0xff)]);
        foreach (var length in lengths)
        {
            byte[][] frames =
            [
                length,
                [0x81, 0xad, .. "ResyncRequest"u8, 0x82, 0xa1, (byte)'x', .. length, 0xaa, .. "from_epoch"u8, 9],
                [0x81, 0xa5, .. "Delta"u8, 0x83, 0xaa, .. "base_epoch"u8, 1, 0xa5, .. "epoch"u8, 2, 0xa3, .. "ops"u8, .. length],
            ];
            foreach (var frame in frames)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Assert.ThrowsAny<JsonException>(() => MsgPackWire.Deserialize(frame));
                Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
            }
        }
    }

    [Fact]
    public void WideNodeIdsSurviveMsgPack()
    {
        ulong[] nodes = [200, 201, 40_000, 40_001, 70_000, 70_001, 1_099_511_627_776, 202];
        var delta = new DeltaMessage(300, 301, [.. nodes.Select(node => (DeltaOp)new DeltaOp.Invalidate(node))]);
        var read = Assert.IsType<DeltaMessage>(MsgPackWire.Deserialize(MsgPackWire.Serialize(delta)));
        Assert.Equal((300UL, 301UL), (read.BaseEpoch, read.Epoch));
        Assert.Equal(nodes, read.Ops.Cast<DeltaOp.Invalidate>().Select(op => op.Node));
    }
}
