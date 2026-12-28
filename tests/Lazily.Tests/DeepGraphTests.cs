using System.Text;
using System.Text.Json;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// Semantic trees, charts and views a document controls, nested or chained <see cref="Deep"/> levels: no
/// walk may use a call per level — a stack overflow ends the process, so a regression here aborts the
/// whole test run — and none may cost a pass over the input per level.
/// </summary>
/// <remarks><see cref="DeepGraphReferenceTests"/> checks the same walks against recursive ones.</remarks>
public sealed class DeepGraphTests
{
    private const int Deep = 100_000;

    // -- Semantic tree and the graph under it -------------------------------------------------------

    private static TreeNodeSpec<int> NestedSpec(int bottom)
    {
        var spec = new TreeNodeSpec<int> { Id = "n" + (Deep - 1), Value = bottom };
        for (var i = Deep - 2; i >= 0; i--)
        {
            spec = new TreeNodeSpec<int>
            {
                Id = "n" + i,
                Value = 1,
                Children = new Dictionary<string, TreeNodeSpec<int>> { [spec.Id] = spec },
            };
        }

        return spec;
    }

    [Fact]
    public void ANestedSemanticTree()
    {
        var ctx = new Context();
        var tree = SemTree<int, int>.Build(ctx, NestedSpec(1), (value, children) => value + children.Sum());
        Assert.Equal(Deep, tree.Derived("n0"));
        tree.SetValue("n" + (Deep - 1), 5);
        Assert.Equal(Deep + 4, tree.Derived("n0"));
        for (var i = 0; i < Deep; i++) tree.SetValue("n" + i, 2);
        Assert.Equal(2 * Deep, tree.Derived("n0"));
        ctx.Clear();
        Assert.Equal(2 * Deep, tree.Derived("n0"));
    }

    [Fact]
    public void AFailingFoldAtTheBottomReachesTheRootAndCanBeRepaired()
    {
        var ctx = new Context();
        var tree = SemTree<int, int>.Build(
            ctx,
            NestedSpec(-1),
            (value, children) => value > 0 ? value + children.Sum() : throw new InvalidDataException("bad value"));
        var seen = new List<int?>();
        ctx.Effect(
            c =>
            {
                try
                {
                    seen.Add(tree.Derived("n0", c));
                }
                catch (InvalidDataException)
                {
                    seen.Add(null);
                }

                return null;
            });
        Assert.Throws<InvalidDataException>(() => tree.Derived("n0"));
        tree.SetValue("n" + (Deep - 1), 1);
        Assert.Equal(Deep, tree.Derived("n0"));
        tree.SetValue("n" + (Deep - 1), 2);
        Assert.Equal([null, Deep + 1], seen);
    }

    [Fact]
    public void AChainOfComputedsRefreshes()
    {
        var ctx = new Context();
        var source = ctx.Source(1);
        var last = ctx.Computed(c => source.Get(c));
        for (var i = 0; i < Deep; i++)
        {
            var previous = last;
            last = ctx.Computed(c => previous.Get(c) + 1);
            last.Get();
        }

        source.Set(2);
        Assert.Equal(Deep + 2, last.Get());
    }

    // -- Charts ----------------------------------------------------------------------------------

    private static KeyValuePair<string, StateDef> State(string id, string? parent = null, string? initial = null, string? go = null) =>
        new(id, new StateDef
        {
            Parent = parent,
            Initial = initial,
            On = go is null ? new Dictionary<string, Transition>() : new Dictionary<string, Transition> { ["go"] = new(go, null, [], false) },
        });

    [Fact]
    public void ANestedChart()
    {
        var def = new ChartDef(
            "s0",
            [.. Enumerable.Range(0, Deep).Select(i => State("s" + i, i > 0 ? "s" + (i - 1) : null, i < Deep - 1 ? "s" + (i + 1) : null, i == 0 ? "s1" : null))]);
        var chart = new StateChart(new Context(), def);
        Assert.Equal(["s" + (Deep - 1)], chart.ActiveLeaves());
        Assert.True(chart.Send("go"));
        Assert.Equal(["s" + (Deep - 1)], chart.ActiveLeaves());
        Assert.Equal(Deep, chart.Configuration().Count);
    }

    [Fact]
    public void ACycleOfParentsIsRefused()
    {
        Assert.Throws<ArgumentException>(() => new ChartDef("r", [State("r"), State("a", "b"), State("b", "a")]));
        Assert.Throws<ArgumentException>(() => new ChartDef("a", [State("a", "b"), State("b", "a")]));
    }

    [Fact]
    public void ACycleOfInitialStatesIsRefused()
    {
        var def = new ChartDef(
            "r",
            [State("r", initial: "idle"), State("idle", "r", go: "a"), State("a", "r", "b"), State("b", "a", "a"), State("leaf", "b")]);
        var chart = new StateChart(new Context(), def);
        Assert.Throws<ArgumentException>(() => chart.Send("go"));
        Assert.Equal(["idle"], chart.ActiveLeaves());
        var fromTheStart = new ChartDef("r", [State("r", initial: "a"), State("a", "r", "r"), State("leaf", "a")]);
        Assert.Throws<ArgumentException>(() => new StateChart(new Context(), fromTheStart));
    }

    // -- Views -----------------------------------------------------------------------------------

    /// <summary>The nesting JsonDocument is given here; its own cost grows with the square of it.</summary>
    private const int DeepJson = 10_000;

    private static JsonElement Parse(string json) =>
        JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = int.MaxValue }).RootElement;

    private static View Install(string nodes) =>
        View.Install(new Context(), Parse("{\"id\":\"v\",\"root\":\"n0\",\"signals\":{\"s\":{\"initial\":1}},\"nodes\":{" + nodes + "}}"));

    private static string Nest(string open, string inner, string close) =>
        new StringBuilder().Insert(0, open, DeepJson).Append(inner).Append(string.Concat(Enumerable.Repeat(close, DeepJson))).ToString();

    [Fact]
    public void AChainOfViewChildren()
    {
        var nodes = Enumerable.Range(0, Deep).Select(
            i => $"\"n{i}\":{{\"role\":\"region\",\"children\":[{(i < Deep - 1 ? $"\"n{i + 1}\"" : "")}]}}");
        var layout = Install(string.Join(",", nodes)).LayoutJson();
        Assert.Equal(Enumerable.Range(0, Deep).Select(i => "n" + i), layout.Select(row => row["id"]));
    }

    [Fact]
    public void NestedViewExpressionsAndEffects()
    {
        var text = Nest("{\"op\":\"concat\",\"args\":[", "{\"op\":\"ref\",\"args\":[\"s\"]}", "]}");
        var hidden = Nest("{\"op\":\"if\",\"args\":[true,", "{\"op\":\"eq\",\"args\":[{\"op\":\"ref\",\"args\":[\"s\"]},7]}", ",false]}");
        var sum = Nest("{\"op\":\"call\",\"args\":[\"add\",", "3", ",0]}");
        var effect = Nest(
            "{\"op\":\"batch\",\"args\":[",
            "{\"op\":\"set\",\"args\":[\"s\",{\"op\":\"call\",\"args\":[\"add\",4," + sum + "]}]}",
            "]}");
        var view = Install($"\"n0\":{{\"role\":\"button\",\"text\":{text},\"hidden\":{hidden},\"effects\":{{\"activate\":{effect}}}}}");
        Assert.Equal("1", view.ExpressionsJson()["n0.text"]);
        Assert.Equal(false, view.ExpressionsJson()["n0.hidden"]);
        Assert.Equal(7L, Assert.Single(view.DispatchJson("n0", "activate", Parse("null")))["value"]);
        Assert.Equal("7", view.ExpressionsJson()["n0.text"]);
        Assert.Equal(true, view.ExpressionsJson()["n0.hidden"]);
    }
}
