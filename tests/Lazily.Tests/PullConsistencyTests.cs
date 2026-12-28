using System.Collections.Concurrent;
using Xunit;

namespace Lazily.Tests;

/// <summary>
/// A read must return what a plain recomputation from the sources returns, whatever was read, and so
/// refreshed, on the way there.
/// </summary>
public sealed class PullConsistencyTests
{
    /// <summary>One graph of integers on one of the contexts; nodes are numbered in the order they are made.</summary>
    private abstract class IntGraph
    {
        public abstract int Source(int value);

        public abstract int Computed(Func<Func<int, int>, int> body);

        /// <summary>Runs an effect that reads <paramref name="ids"/> and hands what it read to <paramref name="seen"/>.</summary>
        public abstract void Watch(int[] ids, Action<int[]> seen);

        public abstract void Set(int id, int value);

        public abstract void Batch(Action writes);

        /// <summary>The untracked read.</summary>
        public abstract int Read(int id);

        /// <summary>Waits for effects that run on their own.</summary>
        public virtual void Settle() { }
    }

    private sealed class PlainGraph(bool locked) : IntGraph
    {
        private readonly Context _plain = new();
        private readonly ThreadSafeContext _safe = new();
        private readonly List<object> _nodes = [];

        private T With<T>(Func<Context, T> use) => locked ? _safe.WithLock(use) : use(_plain);

        private int Add(Func<Context, object> make)
        {
            _nodes.Add(With(make));
            return _nodes.Count - 1;
        }

        private int ReadNode(IComputeOps ops, int id) =>
            _nodes[id] is Source<int> source ? source.Get(ops) : ((Computed<int>)_nodes[id]).Get(ops);

        public override int Source(int value) => Add(ctx => ctx.Source(value));

        public override int Computed(Func<Func<int, int>, int> body) =>
            Add(ctx => ctx.Computed(c => body(id => ReadNode(c, id))));

        public int ComputedWithUntracked(Func<Func<int, int>, Func<int, int>, int> body) =>
            Add(ctx => ctx.Computed(c => body(id => ReadNode(c, id), id => ReadNode(c.Untracked(), id))));

        public override void Watch(int[] ids, Action<int[]> seen) =>
            With(ctx => ctx.Effect(c =>
            {
                seen([.. ids.Select(id => ReadNode(c, id))]);
                return null;
            }));

        public override void Set(int id, int value)
        {
            var source = (Source<int>)_nodes[id];
            if (locked) _safe.Set(source, value); else source.Set(value);
        }

        public override void Batch(Action writes)
        {
            if (locked) _safe.Batch(writes); else _plain.Batch(writes);
        }

        public override int Read(int id) => With(ctx => ReadNode(ctx, id));
    }

    private sealed class SuspendingGraph : IntGraph
    {
        private readonly AsyncContext _ctx = new();
        private readonly List<object> _nodes = [];

        private static int Wait(Task<int> read) => read.GetAwaiter().GetResult();

        private int ReadNode(AsyncCompute c, int id) =>
            _nodes[id] is AsyncSource<int> source ? c.Track(source) : Wait(c.TrackAsync((AsyncComputed<int>)_nodes[id]));

        public override int Source(int value)
        {
            _nodes.Add(_ctx.Source(value));
            return _nodes.Count - 1;
        }

        public override int Computed(Func<Func<int, int>, int> body)
        {
            _nodes.Add(_ctx.Computed(c => Task.FromResult(body(id => ReadNode(c, id)))));
            return _nodes.Count - 1;
        }

        public override void Watch(int[] ids, Action<int[]> seen)
        {
            _ctx.Effect(c =>
            {
                seen([.. ids.Select(id => ReadNode(c, id))]);
                return Task.FromResult<Func<Task>?>(null);
            });
            Settle();
        }

        public override void Set(int id, int value) => ((AsyncSource<int>)_nodes[id]).Set(value);

        public override void Batch(Action writes) => _ctx.Batch(writes);

        public override int Read(int id) =>
            _nodes[id] is AsyncSource<int> source ? source.Peek() : Wait(((AsyncComputed<int>)_nodes[id]).GetAsync());

        public override void Settle() => Assert.True(_ctx.Settle());
    }

    private static IntGraph Make(string context) => context switch
    {
        "Context" => new PlainGraph(locked: false),
        "ThreadSafeContext" => new PlainGraph(locked: true),
        _ => new SuspendingGraph(),
    };

    /// <summary><c>sum</c> refreshes <c>parity</c> and comes out equal: <c>both</c> must still see that <c>parity</c> changed.</summary>
    private static (int S, int Parity, int Sum, int Both) SumAndParity(IntGraph graph)
    {
        var s = graph.Source(0);
        var parity = graph.Computed(read => read(s) % 2);
        var sum = graph.Computed(read => (read(parity) + read(s)) % 2);
        return (s, parity, sum, graph.Computed(read => (10 * read(sum)) + read(parity)));
    }

    [Theory]
    [InlineData("Context")]
    [InlineData("ThreadSafeContext")]
    [InlineData("AsyncContext")]
    public void ADependencyRefreshedByAnotherOneStillCounts(string context)
    {
        var graph = Make(context);
        var (s, _, _, both) = SumAndParity(graph);
        Assert.Equal(0, graph.Read(both));
        graph.Set(s, 3);
        Assert.Equal(1, graph.Read(both));
    }

    [Theory]
    [InlineData("Context")]
    [InlineData("ThreadSafeContext")]
    [InlineData("AsyncContext")]
    public void ADependencyRefreshedByAnotherOneStillRerunsAnEffect(string context)
    {
        var graph = Make(context);
        var (s, parity, sum, both) = SumAndParity(graph);
        var byNode = new ConcurrentQueue<int[]>();
        var direct = new ConcurrentQueue<int[]>();
        graph.Watch([both], byNode.Enqueue);
        graph.Watch([sum, parity], direct.Enqueue);
        graph.Set(s, 3);
        graph.Settle();
        Assert.Equal([[0], [1]], byNode.ToArray());
        Assert.Equal([[0, 0], [0, 1]], direct.ToArray());
    }

    [Theory]
    [InlineData("Context")]
    [InlineData("ThreadSafeContext")]
    [InlineData("AsyncContext")]
    public void AFirstReadFromOutsideRegistersDependencies(string context)
    {
        var graph = Make(context);
        var s = graph.Source(1);
        var inner = graph.Computed(read => read(s) + 1);
        var outer = graph.Computed(read => read(inner) + 1);
        Assert.Equal(3, graph.Read(outer));
        graph.Set(s, 5);
        Assert.Equal(7, graph.Read(outer));
        Assert.Equal(6, graph.Read(inner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFirstReadInsideAnUntrackedWindowRegistersDependencies(bool locked)
    {
        var graph = new PlainGraph(locked);
        var s = graph.Source(1);
        var other = graph.Source(0);
        var inner = graph.Computed(read => read(s) + 1);
        var outer = graph.ComputedWithUntracked((read, untracked) => (100 * read(other)) + untracked(inner));
        Assert.Equal(2, graph.Read(outer));
        graph.Set(s, 5);
        Assert.Equal(2, graph.Read(outer));
        Assert.Equal(6, graph.Read(inner));
        graph.Set(other, 1);
        Assert.Equal(106, graph.Read(outer));
    }

    /// <summary><c>(First * A + B) % Modulus</c>, where B is only read when A is not 0 if <c>Lazy</c>.</summary>
    private sealed record Formula(int A, int B, int First, int Modulus, bool Lazy)
    {
        public int Value(Func<int, int> read)
        {
            var left = read(A);
            return Lazy && left == 0 ? 0 : ((First * left) + read(B)) % Modulus;
        }
    }

    [Theory]
    [InlineData("Context", 2_000)]
    [InlineData("ThreadSafeContext", 2_000)]
    [InlineData("AsyncContext", 300)]
    public void RandomGraphsAgreeWithAPlainRecomputation(string context, int graphs)
    {
        for (var seed = 0; seed < graphs; seed++)
        {
            var random = new Random(seed);
            var graph = Make(context);
            var values = new Dictionary<int, int>();
            var formulas = new Dictionary<int, Formula>();
            for (var i = random.Next(1, 4); i > 0; i--) values[graph.Source(0)] = 0;
            for (var i = random.Next(3, 9); i > 0; i--)
            {
                var known = values.Count + formulas.Count;
                var formula = new Formula(random.Next(known), random.Next(known), random.Next(1, 3), random.Next(2, 4), random.Next(4) == 0);
                formulas[graph.Computed(formula.Value)] = formula;
            }

            int Plain(int id) => values.TryGetValue(id, out var value) ? value : formulas[id].Value(Plain);

            // Inside a batch a computed may still have its value from before the batch.
            void Check(int share, int step, bool compare)
            {
                foreach (var id in formulas.Keys.Where(_ => random.Next(9) < share).OrderBy(_ => random.Next()).ToArray())
                {
                    var value = graph.Read(id);
                    if (compare) Assert.True(Plain(id) == value, $"graph {seed}, step {step}: {id}");
                }
            }

            void Write()
            {
                var id = random.Next(values.Count);
                values[id] = random.Next(6);
                graph.Set(id, values[id]);
            }

            int[] watched = [.. Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(values.Count, values.Count + formulas.Count))];
            int[] last = [];
            if (watched.Length > 0) graph.Watch(watched, read => Volatile.Write(ref last, read));
            for (var step = 0; step < 12; step++)
            {
                if (random.Next(4) == 0)
                {
                    graph.Batch(() =>
                    {
                        for (var i = 0; i < 3; i++)
                        {
                            Write();
                            Check(1, step, compare: false);
                        }
                    });
                }
                else
                {
                    Write();
                }

                graph.Settle();
                Assert.True(watched.Select(Plain).SequenceEqual(Volatile.Read(ref last)), $"graph {seed}, step {step}: effect");
                Check(3, step, compare: true);
            }
        }
    }

    [Fact]
    public void AnEffectThatThrowsDoesNotSilenceTheOnesBehindIt()
    {
        var ctx = new Context();
        var source = ctx.Source(0);
        var before = Watch();
        ctx.Effect(c =>
        {
            if (source.Get(c) == 1) throw new InvalidOperationException("effect");
            return null;
        });
        var after = Watch();

        Assert.Throws<InvalidOperationException>(() => source.Set(1));
        source.Set(2);
        source.Set(3);

        // Which of them ran before the one that threw is not part of the contract.
        Assert.Equal([2, 3], before.TakeLast(2));
        Assert.Equal([2, 3], after.TakeLast(2));

        List<int> Watch()
        {
            var seen = new List<int>();
            ctx.Effect(c =>
            {
                seen.Add(source.Get(c));
                return null;
            });
            return seen;
        }
    }
}
