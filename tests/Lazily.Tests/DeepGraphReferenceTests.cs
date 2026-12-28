using System.Text.Json;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// The walks <see cref="DeepGraphTests"/> takes deep, on small random input, against the plain recursive or
/// repeated-pass form each of them replaced: same results, order and failures.
/// </summary>
public sealed class DeepGraphReferenceTests
{
    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    /// <summary>One slot per node whose compute reads its children's slots, however deep that nests.</summary>
    private sealed class NestedSlots
    {
        private readonly Dictionary<string, (Source<int> Value, Source<IReadOnlyList<string>> Keys, Computed<string> Slot)> _nodes = [];

        internal NestedSlots(Context ctx, TreeNodeSpec<int> spec, FoldFn<int, string> fold) => Build(ctx, spec, fold);

        private Computed<string> Build(Context ctx, TreeNodeSpec<int> spec, FoldFn<int, string> fold)
        {
            var value = ctx.Source(spec.Value);
            var slots = spec.Order.ToDictionary(id => id, id => Build(ctx, spec.Children[id], fold));
            var keys = ctx.Source(spec.Order);
            var slot = ctx.Computed(
                c =>
                {
                    var own = value.Get(c);
                    return fold(own, [.. keys.Get(c).Select(id => slots[id].Get(c))]);
                },
                EqualityComparer<string>.Default);
            _nodes[spec.Id] = (value, keys, slot);
            return slot;
        }

        internal string Read(string id, IComputeOps? ops) => ops is null ? _nodes[id].Slot.Get() : _nodes[id].Slot.Get(ops);

        internal void SetValue(string id, int value) => _nodes[id].Value.Set(value);

        internal void RemoveChild(string parent, string child)
        {
            var keys = _nodes[parent].Keys;
            if (keys.Peek().Contains(child)) keys.Set([.. keys.Peek().Where(key => key != child)]);
        }
    }

    private static string Done(Action action)
    {
        action();
        return "done";
    }

    private static string Outcome(Func<string> read)
    {
        try
        {
            return read();
        }
        catch (InvalidDataException error)
        {
            return "failed: " + error.Message;
        }
    }

    [Fact]
    public void SemanticTrees()
    {
        for (var seed = 0; seed < 3_000; seed++)
        {
            // Two copies of one script: the same edits, reads and fold failures.
            var logs = new[] { new List<string>(), new List<string>() };
            for (var side = 0; side < 2; side++)
            {
                var log = logs[side];
                var random = new Random(seed);
                var size = random.Next(2, 14);
                var parents = Enumerable.Range(0, size).Select(i => i == 0 ? -1 : random.Next(i)).ToArray();
                var values = Enumerable.Range(0, size).Select(i => i == 0 ? 1 : random.Next(4)).ToArray();
                TreeNodeSpec<int> Spec(int node)
                {
                    var children = Enumerable.Range(0, size).Where(i => parents[i] == node).Select(Spec).ToList();
                    return new TreeNodeSpec<int>
                    {
                        Id = "n" + node,
                        Value = values[node],
                        Order = [.. children.Select(child => child.Id)],
                        Children = children.ToDictionary(child => child.Id),
                    };
                }

                string Fold(int value, IReadOnlyList<string> children)
                {
                    log.Add($"fold {value} [{string.Join(", ", children)}]");
                    if (value == 0) throw new InvalidDataException("zero above " + children.Count);
                    var text = $"{value}({string.Concat(children)})";
                    return text[Math.Max(0, text.Length - 12)..];
                }

                var ctx = new Context();
                Func<string, IComputeOps?, string> read;
                Action<string, int> set;
                Action<string, string> remove;
                if (side == 0)
                {
                    var slots = new NestedSlots(ctx, Spec(0), Fold);
                    (read, set, remove) = (slots.Read, slots.SetValue, slots.RemoveChild);
                }
                else
                {
                    var tree = SemTree<int, string>.Build(ctx, Spec(0), Fold);
                    (read, set, remove) = (tree.Derived, tree.SetValue, (parent, child) => tree.RemoveChild(parent, child));
                }

                ctx.Effect(
                    c =>
                    {
                        log.Add("effect " + Outcome(() => read("n0", c)));
                        return null;
                    });
                for (var step = 0; step < 12; step++)
                {
                    var node = random.Next(size);
                    var value = random.Next(4);
                    switch (random.Next(9))
                    {
                        case < 5:
                            // An effect refreshes what it read before it reruns, so a write can throw.
                            log.Add("set " + Outcome(() => Done(() => set("n" + node, value))));
                            break;
                        case 5 when node > 0:
                            log.Add("remove " + Outcome(() => Done(() => remove("n" + parents[node], "n" + node))));
                            break;
                        case 6 when value == 0:
                            ctx.Clear();
                            break;
                        default:
                            log.Add("read " + Outcome(() => read("n" + node, null)));
                            break;
                    }
                }
            }

            Assert.Equal(logs[0], logs[1]);
        }
    }

    [Fact]
    public void ChartDescendants()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var ids = Enumerable.Range(0, random.Next(1, 15)).Select(i => "s" + i).ToList();
            var def = new ChartDef(
                "s0",
                [.. ids.Select((id, i) => new KeyValuePair<string, StateDef>(id, new StateDef { Parent = i == 0 ? null : ids[random.Next(i)] }))]);
            var config = ids.Where(_ => random.Next(2) == 0).ToList();
            foreach (var anc in ids)
            {
                Assert.Equal(config.Where(id => def.IsProperDescendant(id, anc)), def.ProperDescendants(config, anc));
                Assert.Equal(def.AncestorsInclusive(anc).Count - 1, def.Depth(anc));
            }
        }
    }

    private static string Op(string name, params string[] args) => $"{{\"op\":\"{name}\",\"args\":[{string.Join(",", args)}]}}";

    private static string RandomExpr(Random random, int depth)
    {
        string Arg() => RandomExpr(random, depth - 1);
        return (depth == 0 ? random.Next(5) : random.Next(4, 13)) switch
        {
            0 => Pick(random, ["\"\"", "\" a \"", "\"b\""]),
            1 => Pick(random, ["0", "5", "9223372036854775807", "-9223372036854775808"]),
            2 => Pick(random, ["true", "false"]),
            3 => Op("lit", Pick(random, ["0", "1", "2"])),
            4 => Op("ref", Pick(random, ["\"int\"", "\"bool\"", "\"text\""])),
            5 or 6 => Op("if", random.Next(4) > 0 ? Pick(random, ["true", "false"]) : Arg(), Arg(), Arg()),
            7 => Op("eq", Arg(), Arg()),
            8 => Op("concat", [.. Enumerable.Range(0, random.Next(4)).Select(_ => Arg())]),
            9 => Op("trim", Arg()),
            10 => Op("call", "\"not\"", Arg()),
            11 => Op("call", ["\"add\"", .. Enumerable.Range(0, random.Next(2, 4)).Select(_ => Arg())]),
            _ => Op("call", "\"len\"", Arg()),
        };
    }

    private static object RecursiveEval(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString()!;
        if (value.ValueKind == JsonValueKind.Number) return value.GetInt64();
        if (value.ValueKind != JsonValueKind.Object) return value.GetBoolean();
        var args = value.GetProperty("args").EnumerateArray().ToList();
        var name = value.GetProperty("op").GetString()!;
        if (name == "call") name = args[0].GetString()!;
        switch (name)
        {
            case "lit": return RecursiveEval(args[0]);
            case "ref": return args[0].GetString() switch { "int" => 2L, "bool" => true, _ => (object)"é😀" };
            case "if": return RecursiveEval(Expect<bool>(args[0], "if condition must be a boolean") ? args[1] : args[2]);
            case "eq": return RecursiveEval(args[0]).Equals(RecursiveEval(args[1]));
            case "concat": return string.Concat(args.Select(Text));
            case "trim": return Text(args[0]).Trim();
            case "not": return !Expect<bool>(args[1], "not expects a boolean");
            case "len": return (long)Expect<string>(args[1], "len expects a string").EnumerateRunes().Count();
            default:
                var sum = 0L;
                foreach (var arg in args.Skip(1))
                {
                    var term = Expect<long>(arg, "add expects integers");
                    try
                    {
                        sum = checked(sum + term);
                    }
                    catch (OverflowException)
                    {
                        throw new InvalidDataException("add overflow");
                    }
                }

                return sum;
        }

        static T Expect<T>(JsonElement arg, string otherwise) =>
            RecursiveEval(arg) is T typed ? typed : throw new InvalidDataException(otherwise);

        static string Text(JsonElement arg) => RecursiveEval(arg) switch { true => "true", false => "false", var other => other.ToString()! };
    }

    [Fact]
    public void ViewExpressions()
    {
        var random = new Random(1);
        var failures = 0;
        for (var round = 0; round < 5_000; round++)
        {
            var expr = Op("concat", RandomExpr(random, random.Next(5)));
            using var doc = JsonDocument.Parse(
                "{\"id\":\"v\",\"root\":\"n\",\"signals\":{\"int\":{\"initial\":2},\"bool\":{\"initial\":true},\"text\":{\"initial\":\"é😀\"}},"
                + "\"nodes\":{\"n\":{\"role\":\"text\",\"text\":" + expr + "}}}");
            object? expected;
            try
            {
                using var alone = JsonDocument.Parse(expr);
                expected = RecursiveEval(alone.RootElement);
            }
            catch (InvalidDataException error)
            {
                failures++;
                var thrown = Assert.Throws<InvalidOperationException>(() => View.Install(new Context(), doc.RootElement));
                Assert.Equal("n.text: " + error.Message, thrown.Message);
                continue;
            }

            Assert.Equal(expected, View.Install(new Context(), doc.RootElement).ExpressionsJson()["n.text"]);
        }

        Assert.InRange(failures, 500, 4_500);
    }
}
