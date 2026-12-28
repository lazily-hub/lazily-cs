using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace Lazily;

/// <summary>Combines a node's value with its children's derived values.</summary>
/// <typeparam name="TValue">The per-node value type.</typeparam>
/// <typeparam name="TDerived">The folded type.</typeparam>
/// <param name="value">This node's value.</param>
/// <param name="childDerived">The children's folded values, in order.</param>
/// <returns>This node's folded value.</returns>
public delegate TDerived FoldFn<in TValue, TDerived>(TValue value, IReadOnlyList<TDerived> childDerived);

/// <summary>A node spec for <see cref="SemTree{TValue,TDerived}.Build"/>.</summary>
/// <typeparam name="TValue">The per-node value type.</typeparam>
public sealed class TreeNodeSpec<TValue>
{
    /// <summary>The node id, unique within the tree.</summary>
    public required string Id { get; init; }

    /// <summary>The node's value.</summary>
    public required TValue Value { get; init; }

    /// <summary>The ordered child ids. Empty for a leaf.</summary>
    public IReadOnlyList<string> Order { get; init; } = [];

    /// <summary>The child specs, keyed by id.</summary>
    public IReadOnlyDictionary<string, TreeNodeSpec<TValue>> Children { get; init; } =
        new Dictionary<string, TreeNodeSpec<TValue>>(StringComparer.Ordinal);
}

/// <summary>
/// A memoized semantic tree: one guarded memo slot per node, folding that node's value together
/// with its children's folded values.
/// </summary>
/// <remarks>
/// <para>
/// The point is incremental cost. Editing one node recomputes only its ANCESTOR CHAIN — a sibling
/// subtree's memo stays cached, because nothing it depends on changed. And because each memo is
/// equality-guarded, an edit whose fold lands on the same value stops there: a downstream consumer
/// of the root does not re-run. Cost is proportional to the diff, not to the document.
/// </para>
/// <para>
/// The child-slot map is fixed at build time — inserting a brand-new child needs a fresh build, as
/// in the sibling bindings. Removal mutates the parent's ordered-child-keys cell, which is what
/// makes a dropped subtree fall out of the fold.
/// </para>
/// </remarks>
/// <typeparam name="TValue">The per-node value type.</typeparam>
/// <typeparam name="TDerived">The folded type.</typeparam>
public sealed class SemTree<TValue, TDerived>
{
    private readonly Context _ctx;
    private readonly FoldFn<TValue, TDerived> _fold;
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

    // A node whose fold threw, and what it threw, until its parent has read it.
    private Node? _failedNode;
    private ExceptionDispatchInfo? _failure;

    private SemTree(Context ctx, FoldFn<TValue, TDerived> fold)
    {
        _ctx = ctx;
        _fold = fold;
    }

    /// <summary>The root node's id.</summary>
    public string RootId { get; private set; } = "";

    /// <summary>Builds a tree from <paramref name="rootSpec"/>, folding with <paramref name="fold"/>.</summary>
    /// <param name="ctx">The owning context.</param>
    /// <param name="rootSpec">The root node spec.</param>
    /// <param name="fold">The fold.</param>
    /// <returns>The built tree.</returns>
    public static SemTree<TValue, TDerived> Build(
        Context ctx,
        TreeNodeSpec<TValue> rootSpec,
        FoldFn<TValue, TDerived> fold)
    {
        Guard.NotNull(rootSpec, nameof(rootSpec));
        var tree = new SemTree<TValue, TDerived>(ctx, fold) { RootId = rootSpec.Id };
        tree.BuildNodes(rootSpec);
        return tree;
    }

    private void BuildNodes(TreeNodeSpec<TValue> rootSpec)
    {
        // The nodes from the root to here, each with the children still to build. A node's slot is
        // created once all its children have theirs.
        var path = new Stack<(Node Node, IEnumerator<TreeNodeSpec<TValue>> Children)>();
        Open(rootSpec, parent: null);
        while (path.Count > 0)
        {
            var (node, rest) = path.Peek();
            if (rest.MoveNext())
            {
                Open(rest.Current, node);
                continue;
            }

            path.Pop();
            CreateSlot(node);
        }

        void Open(TreeNodeSpec<TValue> spec, Node? parent)
        {
            var node = new Node(parent, _ctx.Source(spec.Value));
            _nodes[spec.Id] = node;
            var children = ChildSpecs(spec);
            node.ChildOrder = [.. children.Select(child => child.Id)];
            if (parent is not null) parent.Children[spec.Id] = node;
            path.Push((node, children.GetEnumerator()));
        }
    }

    private static List<TreeNodeSpec<TValue>> ChildSpecs(TreeNodeSpec<TValue> spec)
    {
        var order = spec.Order.Count > 0
            ? spec.Order
            : [.. spec.Children.Keys.OrderBy(key => key, StringComparer.Ordinal)];
        var children = new List<TreeNodeSpec<TValue>>(order.Count);
        foreach (var childKey in order)
        {
            if (spec.Children.TryGetValue(childKey, out var child)) children.Add(child);
        }

        return children;
    }

    private void CreateSlot(Node node)
    {
        // Boxed behind a fresh list per mutation so the cell's guard fires on a real change and
        // nothing else — the same trick the sibling bindings use for a non-comparable sequence.
        node.ChildKeys = _ctx.Source(node.ChildOrder);

        // Registered AFTER ChildKeys exists, so the memo observes it and a removal invalidates.
        node.Slot = _ctx.Computed(
            c =>
            {
                var value = node.Value.Get(c);
                var children = node.Live(node.ChildKeys!.Get(c));
                Prepare(node, children);
                var derived = new List<TDerived>(children.Count);
                foreach (var child in children) derived.Add(Read(c, child));
                return _fold(value, derived);
            },
            EqualityComparer<TDerived>.Default);
    }

    /// <summary>
    /// Computes the stale part of the subtree below <paramref name="top"/> children first, before
    /// <paramref name="top"/> folds.
    /// </summary>
    /// <remarks>
    /// Left to the folds alone, each first read of a child would nest one compute deeper, and a
    /// stack overflow ends the process. How deep the tree is, is up to whoever wrote the document.
    /// </remarks>
    private void Prepare(Node top, List<Node> children)
    {
        if (_failedNode is { } failed && ReferenceEquals(failed.Parent, top)) return;
        var stale = new List<Node>();
        var pending = new Stack<Node>(children);
        while (pending.Count > 0)
        {
            var next = pending.Pop();
            if (!next.Slot!.Stale) continue;
            stale.Add(next);
            foreach (var child in next.Live(next.ChildKeys!.Peek())) pending.Push(child);
        }

        for (var index = stale.Count - 1; index >= 0; index--)
        {
            var node = stale[index];
            try
            {
                // A child that changes under a reading parent forces that parent, and the mark stays
                // if the parent's fold throws. Here the parent has not subscribed yet.
                if (node.Slot!.Refresh())
                    ReactiveNode.MarkCone([new ReactiveNode.MarkEntry(node.Parent!.Slot!, Force: true)], scheduleEffects: false);
            }
            catch (Exception thrown)
            {
                HandUp(node, top, ExceptionDispatchInfo.Capture(thrown));
                return;
            }
        }
    }

    /// <summary>
    /// Fails every node from <paramref name="failed"/> up to the child of <paramref name="top"/>,
    /// as nested reads would: each parent subscribes to the child that failed, so repairing that
    /// child reaches whoever reads the root, and later siblings are not computed.
    /// </summary>
    private void HandUp(Node failed, Node top, ExceptionDispatchInfo thrown)
    {
        for (var node = failed; ; node = node.Parent!)
        {
            _failedNode = node;
            _failure = thrown;
            var parent = node.Parent!;
            if (ReferenceEquals(parent, top)) return;
            if (parent.Slot!.Dependencies.Contains(node.Slot!)) continue;
            try
            {
                _ = parent.Slot.Get();
            }
            catch (Exception)
            {
                // The failure being handed up; the next round gives it to the parent's parent.
            }
        }
    }

    /// <summary>Reads a child into a running fold; rethrows the failure <see cref="Prepare"/> met there.</summary>
    private TDerived Read(Compute compute, Node child)
    {
        if (_failure is not { } thrown || !ReferenceEquals(child, _failedNode)) return child.Slot!.Get(compute);
        _failedNode = null;
        _failure = null;
        child.Slot!.TrackTo(((IComputeOps)compute).TrackNode);
        thrown.Throw();
        return default!;
    }

    /// <summary>The folded value at <paramref name="id"/>.</summary>
    /// <param name="id">The node id.</param>
    /// <param name="ops">The enclosing computation, when read from inside one.</param>
    /// <returns>The node's folded value.</returns>
    public TDerived Derived(string id, IComputeOps? ops = null)
    {
        var slot = NodeOf(id).Slot!;
        return ops is null ? slot.Get() : slot.Get(ops);
    }

    /// <summary>The memo slot at <paramref name="id"/>, for wiring a downstream consumer.</summary>
    /// <param name="id">The node id.</param>
    /// <returns>The node's memo slot.</returns>
    public Computed<TDerived> Slot(string id) => NodeOf(id).Slot!;

    /// <summary>Writes the value of node <paramref name="id"/>.</summary>
    /// <param name="id">The node id.</param>
    /// <param name="value">The new value.</param>
    public void SetValue(string id, TValue value) => NodeOf(id).Value.Set(value);

    /// <summary>Drops <paramref name="childId"/> from <paramref name="parentId"/>'s ordered children.</summary>
    /// <remarks>The child's slot stays built; it simply stops contributing to the parent's fold.</remarks>
    /// <param name="parentId">The parent node id.</param>
    /// <param name="childId">The child node id.</param>
    /// <returns>Whether the child was present.</returns>
    public bool RemoveChild(string parentId, string childId)
    {
        var parent = NodeOf(parentId);
        var keys = parent.ChildKeys!.Peek();
        if (!keys.Contains(childId, StringComparer.Ordinal)) return false;
        parent.ChildKeys.Set([.. keys.Where(k => !string.Equals(k, childId, StringComparison.Ordinal))]);
        return true;
    }

    private Node NodeOf(string id) =>
        _nodes.TryGetValue(id, out var n) ? n : throw new KeyNotFoundException($"SemTree: unknown node {id}");

    private sealed class Node(Node? parent, Source<TValue> value)
    {
        internal Node? Parent { get; } = parent;

        internal Source<TValue> Value { get; } = value;

        internal Source<IReadOnlyList<string>>? ChildKeys { get; set; }

        /// <summary>The child ids as built; <see cref="ChildKeys"/> holds the current ones.</summary>
        internal IReadOnlyList<string> ChildOrder { get; set; } = [];

        internal Dictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);

        internal Computed<TDerived>? Slot { get; set; }

        /// <summary>The children among <paramref name="keys"/>, in that order.</summary>
        internal List<Node> Live(IReadOnlyList<string> keys)
        {
            var live = new List<Node>(keys.Count);
            foreach (var key in keys)
            {
                if (Children.TryGetValue(key, out var child)) live.Add(child);
            }

            return live;
        }
    }
}
