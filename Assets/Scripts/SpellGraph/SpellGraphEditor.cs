using System;
using System.Collections.Generic;

namespace Lilith.Spells
{
    public sealed class SpellGraphEditResult
    {
        private SpellGraphEditResult(bool success, SpellGraphError error, string message)
        {
            Success = success;
            Error = error;
            Message = message ?? string.Empty;
        }

        public bool Success { get; }
        public SpellGraphError Error { get; }
        public string Message { get; }

        internal static SpellGraphEditResult Succeeded() => new(true, SpellGraphError.None, string.Empty);

        internal static SpellGraphEditResult Failed(SpellGraphError error, string message) => new(false, error, message);

        internal static SpellGraphEditResult From(SpellGraphValidationResult validation)
        {
            return validation.IsValid
                ? Succeeded()
                : Failed(validation.Error, validation.Messages.Count > 0 ? validation.Messages[0] : string.Empty);
        }
    }

    /// <summary>
    /// 背包里的所有编辑都走同一个流程：复制当前图 → 在副本上改 → 完整校验 → 通过才整体替换。
    /// 失败时原图一个字段都不变，界面只需要读返回值决定是否回弹拖拽。
    /// </summary>
    public static class SpellGraphEditor
    {
        /// <summary>拖拽悬停时的预览：与 <see cref="TryConnect"/> 走同一条路径，但不提交。</summary>
        public static SpellGraphEditResult CanConnect(
            SpellGraph graph,
            string parentNodeId,
            SpellGraphNode child,
            int slotIndex,
            int? bookSlotCount = null)
        {
            return Connect(graph, parentNodeId, child, slotIndex, bookSlotCount, commit: false);
        }

        /// <summary>把一个新词元接到父节点的指定槽位；父节点为 <see cref="SpellGraphRules.BookNodeId"/> 时接到根槽。</summary>
        public static SpellGraphEditResult TryConnect(
            SpellGraph graph,
            string parentNodeId,
            SpellGraphNode child,
            int slotIndex,
            int? bookSlotCount = null)
        {
            return Connect(graph, parentNodeId, child, slotIndex, bookSlotCount, commit: true);
        }

        /// <summary>把一个已在图里的节点连同子树改挂到新位置。</summary>
        public static SpellGraphEditResult TryMoveSubtree(
            SpellGraph graph,
            string nodeId,
            string targetParentNodeId,
            int targetSlotIndex,
            int? bookSlotCount = null)
        {
            if (graph == null) return SpellGraphEditResult.Failed(SpellGraphError.InvalidNode, "Graph is null.");

            SpellGraphEdge incoming = graph.FindIncomingEdge(nodeId);
            if (graph.FindNode(nodeId) == null || incoming == null)
            {
                return SpellGraphEditResult.Failed(SpellGraphError.UnknownEdge, "The node is not attached to this graph.");
            }

            if (string.Equals(incoming.ParentNodeId, targetParentNodeId, StringComparison.Ordinal) &&
                targetSlotIndex >= 0 && incoming.SlotIndex == targetSlotIndex)
            {
                return SpellGraphEditResult.Succeeded();
            }

            SpellGraph candidate = graph.Clone();
            candidate.RemoveEdge(incoming);
            candidate.AddEdge(new SpellGraphEdge(targetParentNodeId, nodeId, targetSlotIndex));
            return Commit(graph, candidate, bookSlotCount, allowEmpty: false);
        }

        /// <summary>取下一个节点及其整棵子树；<paramref name="detachedNodeIds"/> 按前序返回，调用方据此把词元放回背包。</summary>
        public static SpellGraphEditResult TryDetach(
            SpellGraph graph,
            string nodeId,
            out List<string> detachedNodeIds,
            int? bookSlotCount = null)
        {
            detachedNodeIds = new List<string>();
            if (graph == null) return SpellGraphEditResult.Failed(SpellGraphError.InvalidNode, "Graph is null.");
            if (graph.FindNode(nodeId) == null || graph.FindIncomingEdge(nodeId) == null)
            {
                return SpellGraphEditResult.Failed(SpellGraphError.UnknownEdge, "The node is not attached to this graph.");
            }

            SpellGraph candidate = graph.Clone();
            List<string> removed = new();
            candidate.RemoveSubtree(nodeId, removed);
            SpellGraphEditResult result = Commit(graph, candidate, bookSlotCount, allowEmpty: true);
            if (result.Success) detachedNodeIds = removed;
            return result;
        }

        private static SpellGraphEditResult Connect(
            SpellGraph graph,
            string parentNodeId,
            SpellGraphNode child,
            int slotIndex,
            int? bookSlotCount,
            bool commit)
        {
            if (graph == null || child == null) return SpellGraphEditResult.Failed(SpellGraphError.InvalidNode, "Graph or token is null.");
            if (graph.FindNode(child.NodeId) != null)
            {
                return SpellGraphEditResult.Failed(SpellGraphError.DuplicateNode, "This token is already in the graph.");
            }

            SpellGraph candidate = graph.Clone();
            candidate.AddNode(child);
            candidate.AddEdge(new SpellGraphEdge(parentNodeId, child.NodeId, slotIndex));
            if (!commit) return SpellGraphEditResult.From(candidate.Validate(bookSlotCount));
            return Commit(graph, candidate, bookSlotCount, allowEmpty: false);
        }

        private static SpellGraphEditResult Commit(SpellGraph graph, SpellGraph candidate, int? bookSlotCount, bool allowEmpty)
        {
            // 取下最后一个根后，法术书允许暂时为空，等待玩家放入新的根。
            bool empty = candidate.Nodes.Count == 0 && candidate.Edges.Count == 0;
            SpellGraphEditResult result = allowEmpty && empty
                ? SpellGraphEditResult.Succeeded()
                : SpellGraphEditResult.From(candidate.Validate(bookSlotCount));
            if (result.Success) graph.CommitFrom(candidate);
            return result;
        }
    }
}
