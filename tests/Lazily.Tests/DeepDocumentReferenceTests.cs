using Xunit;

namespace Lazily.Tests;

/// <summary>
/// The walks <see cref="DeepDocumentTests"/> takes deep, on small random input, against the plain recursive or
/// repeated-pass form each of them replaced: same results, order and failures.
/// </summary>
public sealed class DeepDocumentReferenceTests
{
    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private static byte[] RecursiveKey(byte[]? lower, byte[]? upper)
    {
        var result = new List<byte>();
        for (var i = 0; i <= (lower?.Length ?? 0) + (upper?.Length ?? 0) + 2; i++)
        {
            var low = lower is not null && i < lower.Length ? lower[i] : 0;
            var high = upper is null ? 256 : i < upper.Length ? upper[i] : 0;
            if (low + 1 < high) return [.. result, (byte)((low + high) / 2)];
            result.Add((byte)low);
            if (low < high) return [.. result, .. RecursiveKey((lower ?? []).Skip(i + 1).ToArray(), null)];
        }

        return [.. result, 128];
    }

    [Fact]
    public void KeysBetweenNeighbours()
    {
        var random = new Random(1);
        byte[] digits = [0, 0, 1, 2, 127, 128, 254, 255, 255, 255];
        byte[]? Key() => random.Next(6) == 0 ? null : [.. Enumerable.Range(0, random.Next(5)).Select(_ => Pick(random, digits))];
        for (var round = 0; round < 20_000; round++)
        {
            var (lower, upper) = (Key(), Key());
            var expected = RecursiveKey(lower, upper);
            Assert.Equal(expected, DeepDocumentTests.KeyBetween(typeof(SeqCrdt<string, int>), lower, upper));
            Assert.Equal(expected, DeepDocumentTests.KeyBetween(typeof(LosslessTreeCrdt), lower, upper));
        }
    }

    /// <summary>Replicas that edit concurrently; every operation any of them made.</summary>
    private static List<TreeOp> TreeHistory(Random random)
    {
        LosslessTreeCrdt[] replicas = [new(1), new(2), new(3)];
        for (var step = random.Next(5, 40); step > 0; step--)
        {
            var tree = Pick(random, replicas);
            var nodes = new List<TreeNodeId> { TreeNodeId.Root };
            for (var at = 0; at < nodes.Count; at++) nodes.AddRange(tree.Children(nodes[at]));
            var elements = nodes.Where(node => tree.GetLeafKind(node) is null).ToList();
            var leaves = nodes.Where(node => tree.GetLeafKind(node) is not null).ToList();
            switch (random.Next(8))
            {
                case 0 or 1:
                    tree.CreateNode(Pick(random, elements), NodeSeed.Element("e"));
                    break;
                case 2 or 3:
                    tree.CreateNode(Pick(random, elements), Optional<TreeNodeId>.Some(Pick(random, nodes)), NodeSeed.Leaf(LeafKind.Raw, "abc"));
                    break;
                case 4 when leaves.Count > 0:
                    tree.EditLeaf(Pick(random, leaves), 0, 0, "x");
                    break;
                case 5 when leaves.Count > 0:
                    var leaf = Pick(random, leaves);
                    tree.SplitLeaf(leaf, tree.LeafText(leaf).Length / 2);
                    break;
                case 6 when nodes.Count > 1:
                    tree.TombstoneNode(Pick(random, nodes.Skip(1).ToList()));
                    break;
                case 7:
                    tree.ApplyUpdate(Pick(random, replicas).Diff(tree.Frontier()));
                    break;
            }
        }

        return [.. replicas.SelectMany(tree => tree.Diff(new TreeVersionFrontier()).Operations).GroupBy(op => op.Id).Select(same => same.First())];
    }

    /// <summary>Delivers operations by passing over the buffer until a pass applies nothing.</summary>
    private static void DeliverInPasses(LosslessTreeCrdt tree, IReadOnlyList<TreeOp> operations)
    {
        var nodes = new HashSet<TreeNodeId> { TreeNodeId.Root };
        var held = new HashSet<TreeOpId>();
        while (true)
        {
            var blocked = new List<TreeOp>();
            foreach (var operation in operations)
            {
                var ready = operation.Operation switch
                {
                    CreateNodeOperation create => nodes.Contains(create.Parent),
                    TombstoneNodeOperation tombstone => nodes.Contains(tombstone.Node),
                    ReorderNodeOperation reorder => nodes.Contains(reorder.Node),
                    EditLeafOperation edit => nodes.Contains(edit.Node) && held.Contains(edit.Previous),
                    SplitLeafOperation split => nodes.Contains(split.Node) && held.Contains(split.Previous),
                    _ => throw new InvalidOperationException(),
                };
                if (!ready)
                {
                    blocked.Add(operation);
                    continue;
                }

                tree.ApplyUpdate(new TreeUpdate([operation]));
                held.Add(operation.Id);
                if (operation.Operation is CreateNodeOperation created) nodes.Add(created.Node);
                if (operation.Operation is SplitLeafOperation halved) nodes.Add(halved.NewNode);
            }

            if (blocked.Count == operations.Count) return;
            operations = blocked;
        }
    }

    [Fact]
    public void TreeDeliveryInAnyOrder()
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var operations = TreeHistory(random).OrderBy(_ => random.Next()).ToList();
            var arrived = operations.Skip(random.Next(2)).ToList();
            var expected = new LosslessTreeCrdt(8);
            DeliverInPasses(expected, arrived);
            var actual = new LosslessTreeCrdt(9);
            actual.ApplyUpdate(new TreeUpdate(arrived));
            AssertSame(expected, actual);

            // Whatever was still blocked is applied once the lost operation arrives.
            expected.ApplyUpdate(new TreeUpdate(operations));
            actual.ApplyUpdate(new TreeUpdate(operations.Take(1)));
            AssertSame(expected, actual);
        }

        static void AssertSame(LosslessTreeCrdt expected, LosslessTreeCrdt actual)
        {
            static IEnumerable<TreeOpId> Held(LosslessTreeCrdt tree) => tree.Diff(new TreeVersionFrontier()).Operations.Select(op => op.Id);
            Assert.Equal(Held(expected), Held(actual));
            Assert.Equal(expected.Render(), actual.Render());
            Assert.Equal(expected.LiveNodeCount, actual.LiveNodeCount);
            Assert.Equal(expected.Render(), actual.Copy().Render());
        }
    }
}
