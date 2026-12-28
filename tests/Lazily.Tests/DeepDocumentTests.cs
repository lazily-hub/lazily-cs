using System.Reflection;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// Texts and lossless trees a peer controls, nested or chained <see cref="Deep"/> levels: no
/// walk may use a call per level — a stack overflow ends the process, so a regression here aborts the
/// whole test run — and none may cost a pass over the input per level.
/// </summary>
/// <remarks><see cref="DeepDocumentReferenceTests"/> checks the same walks against recursive ones.</remarks>
public sealed class DeepDocumentTests
{
    private const int Deep = 100_000;

    private static readonly string Letters = string.Concat(Enumerable.Range(0, Deep).Select(i => (char)('a' + (i % 26))));

    // -- Text ------------------------------------------------------------------------------------

    /// <summary>Everything a replica does with a text whose characters form one origin chain.</summary>
    private static void ExerciseText(TextCrdt doc, string text)
    {
        Assert.Equal(text, doc.Text);
        var late = new TextCrdt(90);
        late.ApplyDelta(doc.DeltaSince(new Dictionary<long, long>()).Reverse().ToArray());
        Assert.Equal(text, late.Text);
        var fork = doc.Fork(91);
        var middle = text.Length / 2;
        fork.Insert(middle, '|');
        fork.Delete(0);
        doc.MergeFrom(fork);
        var merged = text[1..middle] + "|" + text[middle..];
        Assert.Equal(merged, doc.Text);
        doc.GarbageCollect(_ => true);
        Assert.Equal(merged, doc.Text);
    }

    [Fact]
    public void TextByOneAuthor() => ExerciseText(TextCrdt.FromString(1, Letters), Letters);

    [Fact]
    public void TextByTwoAuthorsTakingTurns()
    {
        static TextOpId Id(int i) => new(i, 1 + (i % 2));
        var doc = new TextCrdt(3);
        doc.ApplyDelta(
            [.. Enumerable.Range(1, Deep).Select(i => new TextOp(Id(i), Letters[i - 1].ToString(), i == 1 ? null : Id(i - 1), null))]);
        ExerciseText(doc, Letters);
    }

    // -- Keys and the lossless tree ----------------------------------------------------------------

    internal static byte[] KeyBetween(Type owner, byte[]? lower, byte[]? upper) =>
        (byte[])owner.GetMethod("KeyBetween", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [lower, upper])!;

    [Theory]
    [InlineData(typeof(SeqCrdt<string, int>))]
    [InlineData(typeof(LosslessTreeCrdt))]
    public void AKeyAfterARunOf255s(Type owner)
    {
        var run = Enumerable.Repeat((byte)255, Deep).ToArray();
        Assert.Equal([.. run, 128], KeyBetween(owner, run, null));

        // Below `upper` at the first digit, then the same run.
        Assert.Equal([1, .. run, 133], KeyBetween(owner, [1, .. run, 10], [2]));
    }

    private static TreeOp Create(int counter, TreeNodeId parent, IEnumerable<byte> position, NodeSeed seed)
    {
        var id = new TreeOpId(counter, 7);
        return new TreeOp(id, new CreateNodeOperation(new TreeNodeId(id), parent, new TreePosition(position, 7), seed));
    }

    private static NodeSeed Leaf(string text) => NodeSeed.Leaf(LeafKind.Raw, text);

    /// <summary>One element inside another, <see cref="Deep"/> times, with a leaf innermost.</summary>
    private static List<TreeOp> NestedElements()
    {
        var operations = new List<TreeOp>();
        var parent = TreeNodeId.Root;
        for (var i = 1; i <= Deep + 1; i++)
        {
            operations.Add(Create(i, parent, [128], i <= Deep ? NodeSeed.Element("e") : Leaf("leaf")));
            parent = new TreeNodeId(operations[^1].Id);
        }

        return operations;
    }

    [Fact]
    public void ASiblingKeyOf255sFromAPeer()
    {
        var tree = new LosslessTreeCrdt(1);
        var theirs = Create(1, TreeNodeId.Root, Enumerable.Repeat((byte)255, Deep), Leaf("a"));
        tree.ApplyUpdate(new TreeUpdate([theirs]));
        tree.CreateNode(TreeNodeId.Root, Optional<TreeNodeId>.Some(new TreeNodeId(theirs.Id)), Leaf("b"));
        Assert.Equal("ab", tree.Render());
    }

    [Fact]
    public void ANestedTreeFromAPeer()
    {
        var tree = new LosslessTreeCrdt(2);
        tree.ApplyUpdate(new TreeUpdate(NestedElements()));
        Assert.Equal("leaf", tree.Render());
        var copy = new LosslessTreeCrdt(3);
        copy.ApplyUpdate(tree.Diff(new TreeVersionFrontier()));
        Assert.Equal("leaf", copy.Render());
        Assert.Equal("leaf", tree.Fork(4).Render());
    }

    [Fact]
    public void ANestedTreeDeliveredChildrenFirst()
    {
        var operations = NestedElements();
        operations.Reverse();
        var tree = new LosslessTreeCrdt(2);
        tree.ApplyUpdate(new TreeUpdate(operations));
        Assert.Equal("leaf", tree.Render());
        Assert.Equal(Deep + 1, tree.LiveNodeCount);
    }

    [Fact]
    public void AWideTreeFromAPeer()
    {
        var tree = new LosslessTreeCrdt(2);
        tree.ApplyUpdate(
            new TreeUpdate(
                Enumerable.Range(1, Deep).Select(
                    i => Create(i, TreeNodeId.Root, [(byte)(i >> 16), (byte)(i >> 8), (byte)i, 1], Leaf("a")))));
        Assert.Equal(Deep, tree.Render().Length);
    }
}
