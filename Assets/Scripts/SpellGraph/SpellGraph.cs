using System;
using System.Collections.Generic;

namespace Lilith.Spells
{
    /// <summary>词元在法术图中的角色，决定它能挂在谁下面、能接哪些子节点。</summary>
    public enum SpellTokenKind
    {
        Multicast = 1,
        Core = 2,
        Behavior = 3,
        Result = 4,
        Trigger = 5,
    }

    public enum SpellGraphError
    {
        None = 0,
        MissingRoot,
        InvalidRoot,
        InvalidNode,
        DuplicateNode,
        UnknownEdge,
        MultipleParents,
        DuplicateSlot,
        IllegalPort,
        CapacityExceeded,
        Cycle,
        Orphan,
        SlotBudgetExceeded,
        TokenLimitExceeded,
    }

    public static class SpellGraphRules
    {
        /// <summary>法术书本身不是词元节点，根连接用这个保留父节点 id 表示。</summary>
        public const string BookNodeId = "book";
        public const int RootSlotCount = 4;
        public const int DefaultRootSlot = 1;
        public const int MaxNodeCapacity = 4;
        public const int MaxTokenNodes = 64;

        /// <summary>
        /// 父子类型约束：多重施法只接核心；核心接行为、结果或触发；触发再接核心。
        /// 行为和结果是叶子。触发 → 核心这条边让构筑可以嵌套。
        /// </summary>
        public static bool CanParent(SpellTokenKind parent, SpellTokenKind child)
        {
            switch (parent)
            {
                case SpellTokenKind.Multicast:
                case SpellTokenKind.Trigger:
                    return child == SpellTokenKind.Core;
                case SpellTokenKind.Core:
                    return child == SpellTokenKind.Behavior ||
                           child == SpellTokenKind.Result ||
                           child == SpellTokenKind.Trigger;
                default:
                    return false;
            }
        }
    }

    public sealed class SpellGraphNode
    {
        public SpellGraphNode(string nodeId, SpellTokenKind kind, int capacity)
        {
            NodeId = nodeId ?? string.Empty;
            Kind = kind;
            Capacity = Math.Max(0, Math.Min(capacity, SpellGraphRules.MaxNodeCapacity));
        }

        public string NodeId { get; }
        public SpellTokenKind Kind { get; }

        /// <summary>这个词元实例最多能接几个直接子节点（槽位 0 到 Capacity - 1）。</summary>
        public int Capacity { get; }
    }

    public sealed class SpellGraphEdge
    {
        public SpellGraphEdge(string parentNodeId, string childNodeId, int slotIndex)
        {
            ParentNodeId = parentNodeId ?? string.Empty;
            ChildNodeId = childNodeId ?? string.Empty;
            SlotIndex = slotIndex;
        }

        public string ParentNodeId { get; }
        public string ChildNodeId { get; }
        public int SlotIndex { get; }
        public bool IsBookRoot => string.Equals(ParentNodeId, SpellGraphRules.BookNodeId, StringComparison.Ordinal);
    }

    public sealed class SpellGraphValidationResult
    {
        private readonly List<SpellGraphError> errors = new();
        private readonly List<string> messages = new();

        public bool IsValid => errors.Count == 0;

        /// <summary>第一条错误，供界面给出拒绝原因；其余错误仍保留在 <see cref="Errors"/> 里。</summary>
        public SpellGraphError Error => errors.Count > 0 ? errors[0] : SpellGraphError.None;

        public IReadOnlyList<SpellGraphError> Errors => errors;
        public IReadOnlyList<string> Messages => messages;

        public bool Has(SpellGraphError error) => errors.Contains(error);

        internal void Add(SpellGraphError error, string message)
        {
            errors.Add(error);
            messages.Add(message ?? string.Empty);
        }
    }

    /// <summary>
    /// 一本法术书上的词元森林。每个词元最多一个父节点，根节点挂在法术书的四个根槽上。
    /// 校验不信任任何来源：编辑操作的候选副本、读档结果都走同一套规则。
    /// </summary>
    public sealed class SpellGraph
    {
        private enum VisitColor
        {
            White,
            Gray,
            Black,
        }

        private List<SpellGraphNode> nodes = new();
        private List<SpellGraphEdge> edges = new();

        private SpellGraph()
        {
        }

        /// <summary>每次成功提交编辑后加一，界面和存档用它判断构筑是否变化。</summary>
        public int Revision { get; private set; }

        public IReadOnlyList<SpellGraphNode> Nodes => nodes;
        public IReadOnlyList<SpellGraphEdge> Edges => edges;

        public int NonRootNodeCount
        {
            get
            {
                int roots = 0;
                for (int i = 0; i < edges.Count; i++)
                {
                    if (edges[i].IsBookRoot) roots++;
                }

                return Math.Max(0, nodes.Count - roots);
            }
        }

        /// <summary>新建一本只有一个根（多重施法）的法术书。</summary>
        public static SpellGraph Create(string rootNodeId, int rootCapacity, int rootSlot = SpellGraphRules.DefaultRootSlot)
        {
            if (rootSlot < 0 || rootSlot >= SpellGraphRules.RootSlotCount)
                throw new ArgumentOutOfRangeException(nameof(rootSlot), rootSlot, "Root slot is outside the book.");

            SpellGraph graph = new();
            graph.nodes.Add(new SpellGraphNode(rootNodeId, SpellTokenKind.Multicast, rootCapacity));
            graph.edges.Add(new SpellGraphEdge(SpellGraphRules.BookNodeId, rootNodeId, rootSlot));
            return graph;
        }

        /// <summary>按原样装配节点和边，不做校验。读档数据可能已经损坏，调用方随后应调用 <see cref="Validate"/>。</summary>
        public static SpellGraph FromParts(IEnumerable<SpellGraphNode> nodes, IEnumerable<SpellGraphEdge> edges)
        {
            SpellGraph graph = new();
            if (nodes != null) graph.nodes.AddRange(nodes);
            if (edges != null) graph.edges.AddRange(edges);
            graph.nodes.RemoveAll(node => node == null);
            graph.edges.RemoveAll(edge => edge == null);
            return graph;
        }

        public SpellGraphNode FindNode(string nodeId)
        {
            if (string.IsNullOrEmpty(nodeId)) return null;
            for (int i = 0; i < nodes.Count; i++)
            {
                if (string.Equals(nodes[i].NodeId, nodeId, StringComparison.Ordinal)) return nodes[i];
            }

            return null;
        }

        public SpellGraphEdge FindIncomingEdge(string nodeId)
        {
            if (string.IsNullOrEmpty(nodeId)) return null;
            for (int i = 0; i < edges.Count; i++)
            {
                if (string.Equals(edges[i].ChildNodeId, nodeId, StringComparison.Ordinal)) return edges[i];
            }

            return null;
        }

        /// <param name="bookSlotCount">法术书能容纳的非根词元数；为 null 时不检查。</param>
        public SpellGraphValidationResult Validate(int? bookSlotCount = null)
        {
            SpellGraphValidationResult result = new();
            if (nodes.Count > SpellGraphRules.MaxTokenNodes)
            {
                result.Add(SpellGraphError.TokenLimitExceeded, $"Graph has {nodes.Count} nodes; the limit is {SpellGraphRules.MaxTokenNodes}.");
            }

            Dictionary<string, SpellGraphNode> byId = IndexNodes(result);
            Dictionary<string, List<string>> children = new(StringComparer.Ordinal);
            List<string> rootIds = CheckEdges(byId, children, result);
            CheckNodeRoles(byId, children, rootIds, result);

            if (rootIds.Count == 0)
            {
                result.Add(SpellGraphError.MissingRoot, "The spell book has no root token.");
            }
            else
            {
                CheckReachabilityAndCycles(byId, children, rootIds, result);
            }

            if (bookSlotCount.HasValue && NonRootNodeCount > Math.Max(0, bookSlotCount.Value))
            {
                result.Add(SpellGraphError.SlotBudgetExceeded, $"Graph uses {NonRootNodeCount} non-root tokens; the book allows {Math.Max(0, bookSlotCount.Value)}.");
            }

            return result;
        }

        private Dictionary<string, SpellGraphNode> IndexNodes(SpellGraphValidationResult result)
        {
            Dictionary<string, SpellGraphNode> byId = new(StringComparer.Ordinal);
            for (int i = 0; i < nodes.Count; i++)
            {
                SpellGraphNode node = nodes[i];
                if (string.IsNullOrWhiteSpace(node.NodeId) || !Enum.IsDefined(typeof(SpellTokenKind), node.Kind))
                {
                    result.Add(SpellGraphError.InvalidNode, "A node has no id or an unknown token kind.");
                    continue;
                }

                if (string.Equals(node.NodeId, SpellGraphRules.BookNodeId, StringComparison.Ordinal))
                {
                    result.Add(SpellGraphError.DuplicateNode, "The reserved book id cannot be used by a token.");
                    continue;
                }

                if (!byId.TryAdd(node.NodeId, node))
                {
                    result.Add(SpellGraphError.DuplicateNode, $"Node id '{node.NodeId}' appears more than once.");
                }
            }

            return byId;
        }

        /// <summary>逐条检查边：端点存在、槽位不重复、入度至多为 1、父子类型与容量合法。返回根节点 id（按槽位顺序）。</summary>
        private List<string> CheckEdges(
            IReadOnlyDictionary<string, SpellGraphNode> byId,
            Dictionary<string, List<string>> children,
            SpellGraphValidationResult result)
        {
            Dictionary<string, int> inDegree = new(StringComparer.Ordinal);
            Dictionary<string, HashSet<int>> usedSlots = new(StringComparer.Ordinal);
            SortedDictionary<int, string> rootsBySlot = new();

            for (int i = 0; i < edges.Count; i++)
            {
                SpellGraphEdge edge = edges[i];
                if (!byId.TryGetValue(edge.ChildNodeId, out SpellGraphNode child) ||
                    (!edge.IsBookRoot && !byId.ContainsKey(edge.ParentNodeId)))
                {
                    result.Add(SpellGraphError.UnknownEdge, $"Edge '{edge.ParentNodeId}' -> '{edge.ChildNodeId}' references an unknown node.");
                    continue;
                }

                if (string.Equals(edge.ParentNodeId, edge.ChildNodeId, StringComparison.Ordinal))
                {
                    result.Add(SpellGraphError.Cycle, $"Node '{edge.ChildNodeId}' is connected to itself.");
                    continue;
                }

                if (!usedSlots.TryGetValue(edge.ParentNodeId, out HashSet<int> slots))
                {
                    slots = new HashSet<int>();
                    usedSlots[edge.ParentNodeId] = slots;
                }

                if (!slots.Add(edge.SlotIndex))
                {
                    result.Add(SpellGraphError.DuplicateSlot, $"'{edge.ParentNodeId}' uses slot {edge.SlotIndex} more than once.");
                }

                inDegree.TryGetValue(edge.ChildNodeId, out int parents);
                inDegree[edge.ChildNodeId] = parents + 1;
                if (parents >= 1)
                {
                    result.Add(SpellGraphError.MultipleParents, $"Node '{edge.ChildNodeId}' has more than one parent.");
                }

                if (!children.TryGetValue(edge.ParentNodeId, out List<string> childIds))
                {
                    childIds = new List<string>();
                    children[edge.ParentNodeId] = childIds;
                }

                childIds.Add(edge.ChildNodeId);

                if (edge.IsBookRoot)
                {
                    if (edge.SlotIndex < 0 || edge.SlotIndex >= SpellGraphRules.RootSlotCount)
                    {
                        result.Add(SpellGraphError.CapacityExceeded, $"The book has {SpellGraphRules.RootSlotCount} root slots; slot {edge.SlotIndex} does not exist.");
                    }
                    else
                    {
                        rootsBySlot[edge.SlotIndex] = edge.ChildNodeId;
                    }

                    if (child.Kind != SpellTokenKind.Multicast)
                    {
                        result.Add(SpellGraphError.InvalidRoot, "Book root slots accept Multicast tokens only.");
                    }

                    continue;
                }

                SpellGraphNode parent = byId[edge.ParentNodeId];
                if (!SpellGraphRules.CanParent(parent.Kind, child.Kind))
                {
                    result.Add(SpellGraphError.IllegalPort, $"{parent.Kind} cannot take a {child.Kind} child.");
                }
                else if (edge.SlotIndex < 0 || edge.SlotIndex >= parent.Capacity)
                {
                    result.Add(SpellGraphError.CapacityExceeded, $"'{parent.NodeId}' has {parent.Capacity} slots; slot {edge.SlotIndex} does not exist.");
                }
            }

            return new List<string>(rootsBySlot.Values);
        }

        private static void CheckNodeRoles(
            IReadOnlyDictionary<string, SpellGraphNode> byId,
            IReadOnlyDictionary<string, List<string>> children,
            ICollection<string> rootIds,
            SpellGraphValidationResult result)
        {
            foreach (SpellGraphNode node in byId.Values)
            {
                if (node.Kind == SpellTokenKind.Multicast && !rootIds.Contains(node.NodeId))
                {
                    result.Add(SpellGraphError.InvalidRoot, $"Multicast '{node.NodeId}' must sit directly on a book root slot.");
                }

                if (node.Kind != SpellTokenKind.Core || !children.TryGetValue(node.NodeId, out List<string> childIds))
                {
                    continue;
                }

                int behaviors = 0;
                for (int i = 0; i < childIds.Count; i++)
                {
                    if (byId[childIds[i]].Kind == SpellTokenKind.Behavior) behaviors++;
                }

                if (behaviors > 1)
                {
                    result.Add(SpellGraphError.CapacityExceeded, $"Core '{node.NodeId}' accepts at most one Behavior.");
                }
            }
        }

        /// <summary>
        /// 三色 DFS：白 = 未访问，灰 = 在当前递归栈上，黑 = 子树已检查完。走到灰色节点即说明有环。
        /// 第一遍从法术书根出发，标出可达节点；第二遍从剩下的白色节点出发。
        /// 单父约束下，环上的节点不可能再被根到达，所以只有第二遍才能把“环”和“普通孤立分支”区分开，
        /// 例如把一个核心拖到它自己的子孙触发器下面。
        /// </summary>
        private static void CheckReachabilityAndCycles(
            IReadOnlyDictionary<string, SpellGraphNode> byId,
            IReadOnlyDictionary<string, List<string>> children,
            IReadOnlyList<string> rootIds,
            SpellGraphValidationResult result)
        {
            Dictionary<string, VisitColor> colors = new(StringComparer.Ordinal);
            foreach (string nodeId in byId.Keys)
            {
                colors[nodeId] = VisitColor.White;
            }

            for (int i = 0; i < rootIds.Count; i++)
            {
                Visit(rootIds[i], children, colors, result);
            }

            List<string> unreachable = new();
            foreach (KeyValuePair<string, VisitColor> pair in colors)
            {
                if (pair.Value == VisitColor.White) unreachable.Add(pair.Key);
            }

            for (int i = 0; i < unreachable.Count; i++)
            {
                if (colors[unreachable[i]] == VisitColor.White)
                {
                    Visit(unreachable[i], children, colors, result);
                }
            }

            for (int i = 0; i < unreachable.Count; i++)
            {
                result.Add(SpellGraphError.Orphan, $"Node '{unreachable[i]}' is not reachable from a book root.");
            }
        }

        private static void Visit(
            string nodeId,
            IReadOnlyDictionary<string, List<string>> children,
            IDictionary<string, VisitColor> colors,
            SpellGraphValidationResult result)
        {
            colors[nodeId] = VisitColor.Gray;
            if (children.TryGetValue(nodeId, out List<string> childIds))
            {
                for (int i = 0; i < childIds.Count; i++)
                {
                    string childId = childIds[i];
                    switch (colors[childId])
                    {
                        case VisitColor.Gray:
                            result.Add(SpellGraphError.Cycle, $"Edge '{nodeId}' -> '{childId}' closes a cycle.");
                            break;
                        case VisitColor.White:
                            Visit(childId, children, colors, result);
                            break;
                    }
                }
            }

            colors[nodeId] = VisitColor.Black;
        }

        internal SpellGraph Clone()
        {
            // 节点和边都不可变，复制两张列表即可得到互不影响的候选图。
            return new SpellGraph
            {
                nodes = new List<SpellGraphNode>(nodes),
                edges = new List<SpellGraphEdge>(edges),
                Revision = Revision,
            };
        }

        internal void AddNode(SpellGraphNode node) => nodes.Add(node);

        internal void AddEdge(SpellGraphEdge edge) => edges.Add(edge);

        internal bool RemoveEdge(SpellGraphEdge edge) => edges.Remove(edge);

        /// <summary>按槽位顺序前序收集子树，并从图中移除这些节点及其相连的边。</summary>
        internal void RemoveSubtree(string nodeId, ICollection<string> removedIds)
        {
            List<SpellGraphEdge> childEdges = new();
            for (int i = 0; i < edges.Count; i++)
            {
                if (string.Equals(edges[i].ParentNodeId, nodeId, StringComparison.Ordinal)) childEdges.Add(edges[i]);
            }

            childEdges.Sort((left, right) => left.SlotIndex.CompareTo(right.SlotIndex));
            removedIds.Add(nodeId);
            for (int i = 0; i < childEdges.Count; i++)
            {
                RemoveSubtree(childEdges[i].ChildNodeId, removedIds);
            }

            nodes.RemoveAll(node => string.Equals(node.NodeId, nodeId, StringComparison.Ordinal));
            edges.RemoveAll(edge => string.Equals(edge.ParentNodeId, nodeId, StringComparison.Ordinal) ||
                                    string.Equals(edge.ChildNodeId, nodeId, StringComparison.Ordinal));
        }

        /// <summary>用已校验的候选图整体替换当前状态。</summary>
        internal void CommitFrom(SpellGraph candidate)
        {
            nodes = candidate.nodes;
            edges = candidate.edges;
            Revision++;
        }
    }
}
