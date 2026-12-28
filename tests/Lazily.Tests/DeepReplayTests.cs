using System.Text;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// Observed values nested far beyond the call stack. An overflow ends the process, so a regression here
/// aborts the whole test run; one that copies or renders a value once per level never finishes.
/// </summary>
/// <remarks><see cref="ReplayEncodingReferenceTests"/> checks the same walks against recursive ones.</remarks>
public sealed class DeepReplayTests
{
    public static TheoryData<int> Depths => [20_000, 200_000];

    private static object? Nest(int depth, object? bottom, Func<object?, object?> wrap)
    {
        for (var i = 0; i < depth; i++) bottom = wrap(bottom);
        return bottom;
    }

    // The encoding of `depth` wrappers, each framing `before` + the inner encoding + `after`.
    private static byte[] Framed(int depth, string bottom, char tag, string before, string after = "")
    {
        var heads = new string[depth];
        var length = (long)bottom.Length;
        for (var i = 0; i < depth; i++)
        {
            length += before.Length + after.Length;
            heads[i] = $"{tag}{length}:{before}";
            length += heads[i].Length - before.Length;
        }

        var text = new StringBuilder();
        for (var i = depth - 1; i >= 0; i--) text.Append(heads[i]);
        text.Append(bottom);
        for (var i = 0; i < depth; i++) text.Append(after);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static void AssertBytes(byte[] expected, object? value) =>
        Assert.True(expected.AsSpan().SequenceEqual(ReplayEncoding.Bytes(value)), "the bytes differ");

    [Theory]
    [MemberData(nameof(Depths))]
    public void EveryContainerEncodesAtAnyDepth(int depth)
    {
        AssertBytes(Framed(depth, "i1:7", 'l', ""), Nest(depth, 7L, item => new object?[] { item }));
        AssertBytes(
            Framed(depth, "i1:7", 't', ""),
            Nest(depth, 7L, item => new HashSet<object?>(ReferenceEqualityComparer.Instance) { item }));
        AssertBytes(
            Framed(depth, "i1:7", 'v', "i1:1s1:e"),
            Nest(depth, 7L, item => new ReplayEvent(1, "e", item)));

        // Two entries that arrive out of order, so every level is sorted.
        AssertBytes(
            Framed(depth, "i1:7", 'm', "s1:a", "s1:bi1:1"),
            Nest(depth, 7L, item => new Dictionary<string, object?> { ["b"] = 1L, ["a"] = item }));

        // Nested in the KEY.
        AssertBytes(
            Framed(depth, "i1:7", 'm', "", "n0:"),
            Nest(depth, 7L, item => new Dictionary<object, object?>(ReferenceEqualityComparer.Instance) { [item!] = null }));
    }

    [Theory]
    [MemberData(nameof(Depths))]
    public void DeepSetMembersAreOrderedByTheirWholeEncoding(int depth)
    {
        var one = Nest(depth, 1L, item => new[] { item });
        var two = Nest(depth, 2L, item => new[] { item });
        Assert.Equal(
            ReplayEncoding.Digest(new HashSet<object?>(ReferenceEqualityComparer.Instance) { one, two }),
            ReplayEncoding.Digest(new HashSet<object?>(ReferenceEqualityComparer.Instance) { two, one }));
    }

    [Theory]
    [MemberData(nameof(Depths))]
    public void AnUndefinedValueAtTheBottomIsRefusedWithItsPath(int depth)
    {
        var error = Assert.Throws<ReplayEncodingException>(
            () => ReplayEncoding.Bytes(Nest(depth, new object(), item => new[] { item })));
        Assert.StartsWith("value[0][0]", error.Message, StringComparison.Ordinal);
        Assert.Contains("[0]: System.Object has no canonical", error.Message, StringComparison.Ordinal);
        Assert.True(error.Message.Length > depth * 3);
    }

    [Fact]
    public void AValueThatContainsItselfIsRefusedAndOneThatRepeatsIsNot()
    {
        var loop = new List<object?>();
        var map = new Dictionary<string, object?> { ["back"] = loop };
        loop.Add(map);
        var error = Assert.Throws<ReplayEncodingException>(() => ReplayEncoding.Digest(loop));
        Assert.StartsWith("value[0][back]: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("contains itself", error.Message, StringComparison.Ordinal);

        var self = new List<object?>();
        self.Add(self);
        Assert.Equal("[<cyclic List`1>]", ReplayEncoding.Preview(self));

        var shared = new[] { 1L };
        Assert.Equal(
            "l14:l4:i1:1l4:i1:1",
            Encoding.ASCII.GetString(ReplayEncoding.Bytes(new object[] { shared, shared })));
    }

    [Theory]
    [MemberData(nameof(Depths))]
    public void ADeepValueIsRecordedProvedAndReported(int depth)
    {
        var log = ReplayLog.FromRecords([("set", Nest(depth, 1L, item => new[] { item }))]);
        var recorded = new ReplayHarness(() => new Holder(null)).Prove(log);

        var lists = Assert.Single(new ReplayHarness(() => new Holder(Nest(depth, 2L, item => new[] { item })))
            .Check(log, recorded));
        Assert.Equal(new string('[', 119) + "…", lists.Preview);

        var events = Assert.Single(new ReplayHarness(() => new Holder(Nest(depth, 2L, item => new ReplayEvent(1, "e", item))))
            .Check(log, recorded));
        Assert.StartsWith("ReplayEvent { Seq = 1, Name = e, Payload = ReplayEvent {", events.Preview, StringComparison.Ordinal);
    }

    private sealed class Holder(object? replacement) : IReplayGraph
    {
        private object? _value;

        public void Apply(ReplayEvent replayEvent) => _value = replacement ?? replayEvent.Payload;

        public IReadOnlyDictionary<string, object?> Observe() =>
            new Dictionary<string, object?> { ["cell"] = _value };
    }
}
