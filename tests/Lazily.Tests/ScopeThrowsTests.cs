using Xunit;

namespace Lazily.Tests;

/// <summary>
/// A scope that closes disposes every member, also when a cleanup throws. The caller gets the
/// first error.
/// </summary>
public sealed class ScopeThrowsTests
{
    /// <summary>
    /// A source, a computed and one effect for each entry of <c>errors</c>. The cleanup of an
    /// effect throws its entry, unless the entry is null.
    /// </summary>
    private sealed class Members
    {
        private readonly Context _ctx;
        private readonly Source<int> _source;
        private readonly List<ReactiveNode> _nodes = [];
        private readonly List<int> _cleaned = [];
        private readonly int[] _runs;

        internal Members(Context ctx, TeardownScope scope, params Exception?[] errors)
        {
            _ctx = ctx;
            _source = ctx.Source(0);
            _runs = new int[errors.Length];
            _nodes.Add(scope.Own(ctx.Source(0)));
            var computed = scope.Own(ctx.Computed<int>(c => _source.Get(c)));
            computed.Get();
            _nodes.Add(computed);
            for (var i = 0; i < errors.Length; i++)
            {
                var (index, error) = (i, errors[i]);
                _nodes.Add(scope.Own(ctx.Effect(c =>
                {
                    _source.Get(c);
                    _runs[index]++;
                    return () =>
                    {
                        _cleaned.Add(index);
                        if (error is not null) throw error;
                    };
                })));
            }
        }

        internal void AssertGone()
        {
            // Every cleanup ran once, the last effect first.
            Assert.Equal(Enumerable.Range(0, _runs.Length).Reverse(), _cleaned);
            Assert.All(_nodes, node => Assert.True(_ctx.IsDisposed(node)));
            Assert.Equal(0, _ctx.DependentCount(_source));
            _source.Set(1);
            Assert.All(_runs, runs => Assert.Equal(1, runs));
        }
    }

    [Fact]
    public void CloseDisposesEveryMemberWhenACleanupThrows()
    {
        var ctx = new Context();
        var scope = ctx.Scope();
        var error = new InvalidOperationException("cleanup");
        var members = new Members(ctx, scope, null, error, null);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(scope.Close));
        Assert.Equal(0, scope.Count);
        scope.Close(); // a second Close does nothing
        members.AssertGone();
    }

    private static void CleanupThatThrows() => throw new InvalidOperationException("first");

    [Fact]
    public void TheFirstOfSeveralErrorsReachesTheCallerWithItsStack()
    {
        var ctx = new Context();
        var scope = ctx.Scope();
        // The last effect is disposed first.
        var members = new Members(
            ctx, scope, new InvalidOperationException("third"), new InvalidOperationException("second"));
        scope.Own(ctx.Effect(_ => CleanupThatThrows));
        var error = Assert.Throws<InvalidOperationException>(scope.Close);
        Assert.Equal("first", error.Message);
        Assert.Contains(nameof(CleanupThatThrows), error.StackTrace);
        members.AssertGone();
    }

    [Fact]
    public void WithScopeDisposesEveryMemberWhenACleanupThrows()
    {
        var ctx = new Context();
        var error = new InvalidOperationException("cleanup");
        Members? members = null;
        Assert.Same(error, Assert.Throws<InvalidOperationException>(
            () => ctx.WithScope(scope => members = new Members(ctx, scope, null, error, null))));
        members!.AssertGone();
    }

    // --- async ----------------------------------------------------------------

    private static Task Teardown(string what, AsyncContext ctx, AsyncTeardownScope scope) =>
        (what == "scope" ? scope.CloseAsync() : ctx.DisposeAsync()).AsTask();

    /// <summary>The async plane ignores the error of a cleanup, so none reaches the caller.</summary>
    [Theory]
    [InlineData("scope")]
    [InlineData("context")]
    public async Task AsyncTeardownFinishesWhenCleanupsThrow(string what)
    {
        await using var ctx = new AsyncContext();
        var source = ctx.Source(0);
        var scope = ctx.Scope();
        var cleaned = 0;
        var effects = Enumerable.Range(0, 3).Select(_ => scope.Own(ctx.Effect(cc =>
        {
            cc.Track(source);
            return Task.FromResult<Func<Task>?>(() =>
            {
                cleaned++;
                throw new InvalidOperationException("cleanup");
            });
        }))).ToArray();
        Assert.True(ctx.Settle(TimeSpan.FromSeconds(10)));

        await Teardown(what, ctx, scope);
        Assert.Equal(3, cleaned);
        Assert.All(effects, effect => Assert.False(effect.IsActive));
    }

    /// <summary>
    /// Disposing an effect cancels the token of its body, which runs the callbacks that the body
    /// registered on it. They are cleanups too, so their errors are ignored as well.
    /// </summary>
    [Theory]
    [InlineData("scope")]
    [InlineData("context")]
    public async Task AsyncTeardownFinishesWhenCancellationCallbacksOfEffectsThrow(string what)
    {
        await using var ctx = new AsyncContext();
        var source = ctx.Source(0);
        var scope = ctx.Scope();
        var cleaned = 0;
        var effects = Enumerable.Range(0, 3).Select(_ => scope.Own(ctx.Effect(cc =>
        {
            cc.Track(source);
            cc.Token.Register(() => throw new InvalidOperationException("callback"));
            return Task.FromResult<Func<Task>?>(() =>
            {
                cleaned++;
                return Task.CompletedTask;
            });
        }))).ToArray();
        Assert.True(ctx.Settle(TimeSpan.FromSeconds(10)));

        await Teardown(what, ctx, scope);
        Assert.Equal(3, cleaned);
        Assert.All(effects, effect => Assert.False(effect.IsActive));
        Assert.Equal(0, ctx.DependentCount(source.Node));
    }

    /// <summary>
    /// Starts a read of two computeds. Their first run registers a callback that throws and never
    /// ends.
    /// </summary>
    private static async Task<Task<int>[]> StartReads(
        AsyncContext ctx, AsyncTeardownScope scope, AsyncSource<int> source)
    {
        var started = new SemaphoreSlim(0);
        var reads = Enumerable.Range(0, 2).Select(_ => scope.Own(ctx.Computed(async cc =>
        {
            var value = cc.Track(source);
            if (value > 0) return value;
            cc.Token.Register(() => throw new InvalidOperationException("callback"));
            started.Release();
            return await new TaskCompletionSource<int>().Task;
        })).GetAsync()).ToArray();
        foreach (var _ in reads) Assert.True(await started.WaitAsync(TimeSpan.FromSeconds(10)));
        return reads;
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("context")]
    public async Task AsyncTeardownFinishesWhenCancellationCallbacksOfComputedsThrow(string what)
    {
        await using var ctx = new AsyncContext();
        var source = ctx.Source(0);
        var scope = ctx.Scope();
        var cleaned = 0;
        scope.Own(ctx.Effect(_ => Task.FromResult<Func<Task>?>(() =>
        {
            cleaned++;
            return Task.CompletedTask;
        })));
        Assert.True(ctx.Settle(TimeSpan.FromSeconds(10)));
        var reads = await StartReads(ctx, scope, source);

        await Teardown(what, ctx, scope);
        Assert.Equal(1, cleaned);
        foreach (var read in reads)
        {
            // The readers get the disposal error; none is left waiting.
            await Assert.ThrowsAnyAsync<InvalidOperationException>(
                () => read.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        if (what == "scope") Assert.Equal(0, ctx.DependentCount(source.Node));
    }

    /// <summary>A write cancels the runs it makes stale, and their readers get the new value.</summary>
    [Fact]
    public async Task AWriteFinishesWhenCancellationCallbacksThrow()
    {
        await using var ctx = new AsyncContext();
        var source = ctx.Source(0);
        var reads = await StartReads(ctx, ctx.Scope(), source);
        source.Set(1);
        foreach (var read in reads) Assert.Equal(1, await read.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
