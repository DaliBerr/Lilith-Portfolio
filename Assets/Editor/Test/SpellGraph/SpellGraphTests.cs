using System.Collections.Generic;
using Lilith.Spells;
using NUnit.Framework;

public sealed class SpellGraphTests
{
    private const string Book = SpellGraphRules.BookNodeId;

    // 标准构筑：根 → 核心 → { 行为, 结果, 触发 → 核心 → 结果 }
    private static SpellGraph BuildNestedSpell()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 2);
        Connect(graph, "root", Node("core", SpellTokenKind.Core, 4), 0);
        Connect(graph, "core", Node("homing", SpellTokenKind.Behavior), 0);
        Connect(graph, "core", Node("burn", SpellTokenKind.Result), 1);
        Connect(graph, "core", Node("onHit", SpellTokenKind.Trigger, 2), 2);
        Connect(graph, "onHit", Node("subCore", SpellTokenKind.Core, 2), 0);
        Connect(graph, "subCore", Node("split", SpellTokenKind.Result), 0);
        return graph;
    }

    [Test]
    public void NestedSpell_PassesValidation()
    {
        SpellGraph graph = BuildNestedSpell();

        Assert.That(graph.Validate(bookSlotCount: 6).IsValid, Is.True);
        Assert.That(graph.Revision, Is.EqualTo(6), "每次成功编辑提交一次。");
    }

    [Test]
    public void MoveCoreUnderItsOwnDescendant_IsRejectedAsCycle_AndGraphIsUnchanged()
    {
        SpellGraph graph = BuildNestedSpell();
        List<SpellGraphEdge> edgesBefore = new(graph.Edges);

        // 把外层核心拖到它自己子树里的触发器下面：单父约束仍满足，但形成 core → onHit → core。
        SpellGraphEditResult result = SpellGraphEditor.TryMoveSubtree(graph, "core", "onHit", 1);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Error, Is.EqualTo(SpellGraphError.Cycle));
        Assert.That(graph.Edges, Is.EqualTo(edgesBefore));
        Assert.That(graph.Revision, Is.EqualTo(6));
    }

    [Test]
    public void LoadedGraph_WithTwoParents_ReportsMultipleParents()
    {
        // 读档数据不经过编辑器，直接装配后校验。
        SpellGraph graph = SpellGraph.FromParts(
            new[]
            {
                Node("root", SpellTokenKind.Multicast, 2),
                Node("a", SpellTokenKind.Core, 2),
                Node("b", SpellTokenKind.Core, 2),
                Node("shared", SpellTokenKind.Result),
            },
            new[]
            {
                new SpellGraphEdge(Book, "root", 1),
                new SpellGraphEdge("root", "a", 0),
                new SpellGraphEdge("root", "b", 1),
                new SpellGraphEdge("a", "shared", 0),
                new SpellGraphEdge("b", "shared", 0),
            });

        SpellGraphValidationResult result = graph.Validate();

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.MultipleParents));
    }

    [Test]
    public void LoadedGraph_DetachedCycleAndDetachedBranch_AreToldApart()
    {
        SpellGraph graph = SpellGraph.FromParts(
            new[]
            {
                Node("root", SpellTokenKind.Multicast, 1),
                Node("core", SpellTokenKind.Core, 1),
                Node("loopCore", SpellTokenKind.Core, 1),
                Node("loopTrigger", SpellTokenKind.Trigger, 1),
                Node("strayResult", SpellTokenKind.Result),
            },
            new[]
            {
                new SpellGraphEdge(Book, "root", 1),
                new SpellGraphEdge("root", "core", 0),
                new SpellGraphEdge("loopCore", "loopTrigger", 0),
                new SpellGraphEdge("loopTrigger", "loopCore", 0),
            });

        SpellGraphValidationResult result = graph.Validate();

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.Cycle));
        Assert.That(result.Errors, Has.Exactly(1).EqualTo(SpellGraphError.Cycle));
        Assert.That(result.Errors, Has.Exactly(3).EqualTo(SpellGraphError.Orphan), "环上两个节点和孤立结果都不可达。");
    }

    [Test]
    public void ConnectResultDirectlyUnderRoot_IsIllegalPort()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 2);

        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, "root", Node("burn", SpellTokenKind.Result), 0);

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.IllegalPort));
        Assert.That(graph.Nodes.Count, Is.EqualTo(1));
    }

    [Test]
    public void ConnectPastNodeCapacity_IsRejected()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 2);
        Connect(graph, "root", Node("core", SpellTokenKind.Core, 1), 0);

        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, "core", Node("burn", SpellTokenKind.Result), 1);

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.CapacityExceeded));
    }

    [Test]
    public void SecondBehaviorOnOneCore_IsRejected()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 1);
        Connect(graph, "root", Node("core", SpellTokenKind.Core, 3), 0);
        Connect(graph, "core", Node("homing", SpellTokenKind.Behavior), 0);

        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, "core", Node("orbit", SpellTokenKind.Behavior), 1);

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.CapacityExceeded));
    }

    [Test]
    public void OccupiedSlot_IsRejected()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 2);
        Connect(graph, "root", Node("coreA", SpellTokenKind.Core, 1), 0);

        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, "root", Node("coreB", SpellTokenKind.Core, 1), 0);

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.DuplicateSlot));
    }

    [Test]
    public void CanConnect_PreviewsWithoutCommitting()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 1);

        SpellGraphEditResult preview = SpellGraphEditor.CanConnect(graph, "root", Node("core", SpellTokenKind.Core, 1), 0);

        Assert.That(preview.Success, Is.True);
        Assert.That(graph.Nodes.Count, Is.EqualTo(1));
        Assert.That(graph.Revision, Is.EqualTo(0));
    }

    [Test]
    public void BookSlotBudget_LimitsNonRootTokens()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 1);
        Connect(graph, "root", Node("core", SpellTokenKind.Core, 2), 0, bookSlotCount: 2);
        Connect(graph, "core", Node("burn", SpellTokenKind.Result), 0, bookSlotCount: 2);

        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, "core", Node("split", SpellTokenKind.Result), 1, bookSlotCount: 2);

        Assert.That(result.Error, Is.EqualTo(SpellGraphError.SlotBudgetExceeded));
    }

    [Test]
    public void Detach_RemovesWholeSubtreeInSlotOrder()
    {
        SpellGraph graph = BuildNestedSpell();

        SpellGraphEditResult result = SpellGraphEditor.TryDetach(graph, "core", out List<string> detached);

        Assert.That(result.Success, Is.True);
        Assert.That(detached, Is.EqualTo(new[] { "core", "homing", "burn", "onHit", "subCore", "split" }));
        Assert.That(graph.Nodes.Count, Is.EqualTo(1));
        Assert.That(graph.Validate().IsValid, Is.True);
    }

    [Test]
    public void DetachLastRoot_LeavesAnEmptyBook()
    {
        SpellGraph graph = SpellGraph.Create("root", rootCapacity: 1);

        SpellGraphEditResult result = SpellGraphEditor.TryDetach(graph, "root", out List<string> detached);

        Assert.That(result.Success, Is.True);
        Assert.That(detached, Is.EqualTo(new[] { "root" }));
        Assert.That(graph.Nodes, Is.Empty);
    }

    private static SpellGraphNode Node(string id, SpellTokenKind kind, int capacity = 0) => new(id, kind, capacity);

    private static void Connect(SpellGraph graph, string parentId, SpellGraphNode child, int slot, int? bookSlotCount = null)
    {
        SpellGraphEditResult result = SpellGraphEditor.TryConnect(graph, parentId, child, slot, bookSlotCount);
        Assert.That(result.Success, Is.True, result.Message);
    }
}
