using System.Text.Json;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// One element per Unicode scalar value, as in every other binding: element ids must match across peers.
/// </summary>
public sealed class TextScalarTests
{
    private const string Mixed = "aé日😀b";

    private static readonly string[] Characters = ["a", "é", "日", "😀", "b"];

    [Fact]
    public void OneElementAndOneOpPerScalar()
    {
        var inserted = new TextCrdt(1);
        inserted.InsertString(0, Mixed);
        foreach (var text in new[] { TextCrdt.FromString(1, Mixed), inserted })
        {
            Assert.Equal(5, text.Length);
            var ops = text.DeltaSince(new Dictionary<long, long>());
            Assert.Equal(Characters, ops.Select(op => op.Character));
            Assert.Equal(Enumerable.Range(1, 5).Select(i => new TextOpId(i, 1)), ops.Select(op => op.Id));
            var decoded = JsonSerializer.Deserialize<TextOp[]>(JsonSerializer.Serialize(ops))!;
            Assert.Equal(ops, decoded);
            var other = new TextCrdt(2);
            other.ApplyDelta([.. decoded.Reverse()]);
            Assert.Equal(Mixed, other.Text);
        }
    }

    [Fact]
    public void IndexesCountScalars()
    {
        var text = TextCrdt.FromString(1, Mixed);
        text.Insert(4, "🙂");
        text.Insert(6, '!');
        Assert.Equal("aé日😀🙂b!", text.Text);
        text.Delete(3);
        Assert.Equal("aé日🙂b!", text.Text);
        text.InsertString(3, "😀-");
        Assert.Equal("aé日😀-🙂b!", text.Text);
        Assert.Equal(8, text.Length);
    }

    [Fact]
    public void ALeafIsEditedSplitAndMergedAtByteOffsets()
    {
        var tree = new LosslessTreeCrdt(1);
        var leaf = tree.CreateNode(TreeNodeId.Root, NodeSeed.Leaf(LeafKind.Token, Mixed));
        var peer = tree.Fork(2);

        // a: 1 byte, é: 2, 日: 3, 😀: 4.
        tree.EditLeaf(leaf, 6, 4, "🙂🙃");
        Assert.Equal("aé日🙂🙃b", tree.Text);
        Assert.Throws<TreeException>(() => tree.EditLeaf(leaf, 8, 0, "x"));
        var edit = Assert.IsType<EditLeafOperation>(Assert.Single(tree.Diff(peer.Frontier()).Operations).Operation);
        Assert.Equal(["😀", "🙂", "🙃"], edit.Delta.Select(op => op.Character));

        var tail = tree.SplitLeaf(leaf, 10);
        var split = Assert.IsType<SplitLeafOperation>(tree.Diff(peer.Frontier()).Operations[^1].Operation);
        Assert.Equal(4, split.ScalarIndex);
        peer.ApplyUpdate(tree.Diff(peer.Frontier()));

        // Both sides rebuilt the leaves from their text: a later edit must find the same ids.
        peer.EditLeaf(tail, 4, 0, "+");
        tree.ApplyUpdate(peer.Diff(tree.Frontier()));
        Assert.Equal("aé日🙂🙃+b", tree.Text);
        tree.MergeAdjacentLeaves(leaf, tail);
        peer.ApplyUpdate(tree.Diff(peer.Frontier()));
        peer.EditLeaf(leaf, 14, 1, "");
        tree.ApplyUpdate(peer.Diff(tree.Frontier()));
        Assert.Equal("aé日🙂🙃b", tree.Text);
        Assert.Equal("aé日🙂🙃b", peer.Text);
    }
}
