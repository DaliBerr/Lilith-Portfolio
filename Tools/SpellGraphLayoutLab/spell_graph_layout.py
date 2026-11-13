#!/usr/bin/env python3
"""Deterministic offline orthogonal layout lab for Lilith spell trees.

The module intentionally has no Unity dependency.  It validates the proposed
four-root spell-book topology, constructs an orthogonal grid layout, checks all
occupancy invariants, and optionally renders PNG/SVG diagnostics.
"""

from __future__ import annotations

import argparse
import hashlib
import itertools
import json
import math
import random
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Iterable, Mapping, Sequence


BOOK_ID = "book"
# Track coordinates use a doubled lattice.  Token centers are even/even;
# the narrow corridors between neighboring placement cells use odd axes.
BOOK_NODE_CENTERS = frozenset(
    (x * 2, y * 2) for x in range(-1, 2) for y in range(-1, 2)
)
BOOK_TRACK_POINTS = frozenset(
    (x, y) for x in range(-2, 3) for y in range(-2, 3)
)
MAX_TOKEN_NODES = 64
MAX_TRIGGER_DEPTH = 4
ROOT_DIRECTIONS = {0: "north", 1: "east", 2: "south", 3: "west"}

KIND_ROOT = "root"
KIND_CORE = "core"
KIND_BEHAVIOR = "behavior"
KIND_RESULT = "result"
KIND_TRIGGER = "trigger"
NODE_KINDS = frozenset(
    {KIND_ROOT, KIND_CORE, KIND_BEHAVIOR, KIND_RESULT, KIND_TRIGGER}
)

PORT_BOOK_ROOT = "book_root"
PORT_ROOT_CORES = "root_cores"
PORT_CORE_BEHAVIOR = "core_behavior"
PORT_CORE_RESULTS = "core_results"
PORT_TRIGGER_CORES = "trigger_cores"
PORT_KINDS = frozenset(
    {
        PORT_BOOK_ROOT,
        PORT_ROOT_CORES,
        PORT_CORE_BEHAVIOR,
        PORT_CORE_RESULTS,
        PORT_TRIGGER_CORES,
    }
)

# Frozen from the previous full-cell renderer using the same normalized
# token=4 / channel=1 physical pitch.  The compact model is required to keep
# the real-token hull (including the book) below 75% for branch-heavy cases.
LEGACY_COMPACTNESS_BASELINES_UNITS4 = {
    "core_all_ports": 9384,
    "trigger_fanout_four": 12144,
    "trigger_depth_four": 37584,
    "asymmetric_mixed": 43924,
    "max_nodes_64_balanced": 101184,
}

Point = tuple[int, int]


@dataclass(frozen=True, order=True)
class LayoutNode:
    id: str
    kind: str
    label: str = ""
    capacity: int | None = None
    is_virtual: bool = False
    parent: str = ""
    incoming_port: str = ""
    incoming_slot: int = -1


@dataclass(frozen=True, order=True)
class LayoutEdge:
    parent: str
    child: str
    port: str
    slot: int
    is_virtual: bool = False

    @property
    def id(self) -> str:
        return f"{self.parent}>{self.port}[{self.slot}]>{self.child}"


@dataclass(frozen=True)
class LayoutGraph:
    version: int
    nodes: tuple[LayoutNode, ...]
    edges: tuple[LayoutEdge, ...]

    @staticmethod
    def from_dict(data: Mapping[str, Any]) -> "LayoutGraph":
        if not isinstance(data, Mapping):
            raise ValueError("Graph document must be a JSON object.")
        version = data.get("version")
        if not isinstance(version, int):
            raise ValueError("Graph field 'version' must be an integer.")
        raw_nodes = data.get("nodes")
        raw_edges = data.get("edges")
        if not isinstance(raw_nodes, list) or not isinstance(raw_edges, list):
            raise ValueError("Graph fields 'nodes' and 'edges' must be arrays.")

        nodes: list[LayoutNode] = []
        for index, raw in enumerate(raw_nodes):
            if not isinstance(raw, Mapping):
                raise ValueError(f"nodes[{index}] must be an object.")
            node_id = raw.get("id")
            kind = raw.get("kind")
            label = raw.get("label", "")
            capacity = raw.get("capacity")
            if not isinstance(node_id, str) or not node_id:
                raise ValueError(f"nodes[{index}].id must be a non-empty string.")
            if not isinstance(kind, str):
                raise ValueError(f"nodes[{index}].kind must be a string.")
            if not isinstance(label, str):
                raise ValueError(f"nodes[{index}].label must be a string.")
            if capacity is not None and not isinstance(capacity, int):
                raise ValueError(f"nodes[{index}].capacity must be an integer.")
            nodes.append(LayoutNode(node_id, kind, label, capacity))

        edges: list[LayoutEdge] = []
        for index, raw in enumerate(raw_edges):
            if not isinstance(raw, Mapping):
                raise ValueError(f"edges[{index}] must be an object.")
            parent = raw.get("parent")
            child = raw.get("child")
            port = raw.get("port")
            slot = raw.get("slot")
            if not isinstance(parent, str) or not parent:
                raise ValueError(f"edges[{index}].parent must be a non-empty string.")
            if not isinstance(child, str) or not child:
                raise ValueError(f"edges[{index}].child must be a non-empty string.")
            if not isinstance(port, str):
                raise ValueError(f"edges[{index}].port must be a string.")
            if not isinstance(slot, int):
                raise ValueError(f"edges[{index}].slot must be an integer.")
            edges.append(LayoutEdge(parent, child, port, slot))

        return LayoutGraph(version, tuple(nodes), tuple(edges))

    def to_dict(self) -> dict[str, Any]:
        nodes: list[dict[str, Any]] = []
        for node in self.nodes:
            item: dict[str, Any] = {
                "id": node.id,
                "kind": node.kind,
            }
            if node.label:
                item["label"] = node.label
            if node.capacity is not None:
                item["capacity"] = node.capacity
            nodes.append(item)
        return {
            "version": self.version,
            "nodes": nodes,
            "edges": [
                {
                    "parent": edge.parent,
                    "child": edge.child,
                    "port": edge.port,
                    "slot": edge.slot,
                }
                for edge in self.edges
            ],
        }


@dataclass(frozen=True)
class ValidationIssue:
    code: str
    message: str
    subject: str = ""

    def to_dict(self) -> dict[str, str]:
        result = {"code": self.code, "message": self.message}
        if self.subject:
            result["subject"] = self.subject
        return result


class GraphValidationError(ValueError):
    def __init__(self, issues: Sequence[ValidationIssue]):
        self.issues = tuple(issues)
        super().__init__("; ".join(f"{issue.code}: {issue.message}" for issue in issues))


class LayoutInvariantError(RuntimeError):
    def __init__(self, issues: Sequence[ValidationIssue]):
        self.issues = tuple(issues)
        super().__init__("; ".join(f"{issue.code}: {issue.message}" for issue in issues))


@dataclass(frozen=True)
class LayoutGeometry:
    """Integer render geometry for deterministic compactness scoring.

    Values are expressed in arbitrary base units.  The default 4:1 ratio
    mirrors the intended Backpack UI proportions without introducing floats
    into the canonical layout hash.
    """

    token_units: int = 4
    channel_units: int = 1

    def __post_init__(self) -> None:
        if self.token_units <= 0:
            raise ValueError("token_units must be a positive integer.")
        if self.channel_units <= 0:
            raise ValueError("channel_units must be a positive integer.")

    @property
    def pitch_units(self) -> int:
        return self.token_units + self.channel_units

    def to_dict(self) -> dict[str, int]:
        return {
            "token_units": self.token_units,
            "channel_units": self.channel_units,
            "pitch_units": self.pitch_units,
        }


@dataclass(frozen=True)
class EdgeRoute:
    edge: LayoutEdge
    net_id: str
    track_points: tuple[Point, ...]


@dataclass
class Fragment:
    root_id: str
    positions: dict[str, Point] = field(default_factory=dict)
    routes: dict[str, EdgeRoute] = field(default_factory=dict)

    @property
    def occupied_points(self) -> set[Point]:
        points = set(self.positions.values())
        for route in self.routes.values():
            points.update(route.track_points)
        return points

    @property
    def bbox(self) -> tuple[int, int, int, int]:
        points = self.occupied_points
        if not points:
            return (0, 0, 0, 0)
        xs = [point[0] for point in points]
        ys = [point[1] for point in points]
        return (min(xs), min(ys), max(xs), max(ys))


@dataclass(frozen=True)
class LayoutMetrics:
    placement_bbox: tuple[int, int, int, int]
    bbox: tuple[int, int, int, int]
    bbox_area: int
    physical_bbox_units2: tuple[int, int, int, int]
    physical_area_units4: int
    real_token_bbox_units2: tuple[int, int, int, int]
    real_token_area_units4: int
    max_manhattan_radius: int
    opposite_extent_imbalance: int
    line_cell_count: int
    shared_line_cell_count: int
    route_length_units2: int
    bend_count: int
    score: tuple[int, int, int, int, int]

    def to_dict(self) -> dict[str, Any]:
        return {
            "placement_bbox": list(self.placement_bbox),
            "track_bbox": list(self.bbox),
            "track_bbox_area": self.bbox_area,
            "physical_bbox_units_x2": list(self.physical_bbox_units2),
            "physical_area_units_x4": self.physical_area_units4,
            "real_token_bbox_units_x2": list(self.real_token_bbox_units2),
            "real_token_area_units_x4": self.real_token_area_units4,
            "max_radius_units_x2": self.max_manhattan_radius,
            "opposite_extent_imbalance_units_x2": self.opposite_extent_imbalance,
            "route_track_point_count": self.line_cell_count,
            "shared_track_point_count": self.shared_line_cell_count,
            "route_length_units_x2": self.route_length_units2,
            "bend_count": self.bend_count,
            "score": list(self.score),
        }


@dataclass(frozen=True)
class LayoutResult:
    display_nodes: Mapping[str, LayoutNode]
    positions: Mapping[str, Point]
    routes: Mapping[str, EdgeRoute]
    root_distances: Mapping[int, int]
    metrics: LayoutMetrics
    geometry: LayoutGeometry
    real_node_count: int
    virtual_slot_count: int
    violations: tuple[ValidationIssue, ...] = ()

    def to_report(self) -> dict[str, Any]:
        canonical: dict[str, Any] = {
            "version": 2,
            "layout_model": "compact_channels",
            "geometry": self.geometry.to_dict(),
            "book": {
                "id": BOOK_ID,
                "placement_span": [3, 3],
                "physical_rect_units_x2": list(_book_rect_units2(self.geometry)),
                "root_slots": {str(slot): direction for slot, direction in ROOT_DIRECTIONS.items()},
            },
            "counts": {
                "real_tokens": self.real_node_count,
                "virtual_slots": self.virtual_slot_count,
                "display_nodes": len(self.display_nodes),
            },
            "display_nodes": [
                {
                    "id": node_id,
                    "kind": node.kind,
                    "label": node.label or node.id,
                    "is_virtual": node.is_virtual,
                    "parent": node.parent,
                    "incoming_port": node.incoming_port,
                    "incoming_slot": node.incoming_slot,
                    "placement": [point[0] // 2, point[1] // 2],
                    "track_center": [point[0], point[1]],
                    "physical_rect_units_x2": list(
                        _node_rect_units2(point, self.geometry)
                    ),
                }
                for node_id, node in sorted(self.display_nodes.items())
                for point in (self.positions[node_id],)
            ],
            "root_distances": {
                str(slot): distance for slot, distance in sorted(self.root_distances.items())
            },
            "routes": [
                {
                    "edge_id": route.edge.id,
                    "parent": route.edge.parent,
                    "child": route.edge.child,
                    "port": route.edge.port,
                    "slot": route.edge.slot,
                    "net_id": route.net_id,
                    "is_virtual": route.edge.is_virtual,
                    "track_points": [[x, y] for x, y in route.track_points],
                    "polyline": [
                        [x, y]
                        for x, y in _route_polyline(self.positions, route)
                    ],
                    "segments": [
                        [[first[0], first[1]], [second[0], second[1]]]
                        for first, second in _route_segments(self.positions, route)
                    ],
                }
                for _, route in sorted(self.routes.items())
            ],
            "metrics": self.metrics.to_dict(),
            "violations": [issue.to_dict() for issue in self.violations],
        }
        digest_source = json.dumps(
            canonical, ensure_ascii=False, sort_keys=True, separators=(",", ":")
        ).encode("utf-8")
        canonical["layout_hash"] = hashlib.sha256(digest_source).hexdigest()
        return canonical


def _coerce_graph(graph: LayoutGraph | Mapping[str, Any]) -> LayoutGraph:
    if isinstance(graph, LayoutGraph):
        return graph
    return LayoutGraph.from_dict(graph)


def validate_graph(graph: LayoutGraph | Mapping[str, Any]) -> list[ValidationIssue]:
    """Return all structural errors without mutating or normalizing the graph."""

    try:
        parsed = _coerce_graph(graph)
    except (TypeError, ValueError) as exc:
        return [ValidationIssue("FORMAT", str(exc))]

    issues: list[ValidationIssue] = []
    if parsed.version != 1:
        issues.append(ValidationIssue("VERSION", "Only graph version 1 is supported."))
    if len(parsed.nodes) > MAX_TOKEN_NODES:
        issues.append(
            ValidationIssue(
                "NODE_LIMIT",
                f"Graph has {len(parsed.nodes)} token nodes; maximum is {MAX_TOKEN_NODES}.",
            )
        )

    nodes: dict[str, LayoutNode] = {}
    for node in parsed.nodes:
        if node.id == BOOK_ID:
            issues.append(
                ValidationIssue("RESERVED_ID", "Token node cannot use reserved id 'book'.", node.id)
            )
        if node.id in nodes:
            issues.append(ValidationIssue("DUPLICATE_NODE", "Duplicate node id.", node.id))
        else:
            nodes[node.id] = node
        if node.kind not in NODE_KINDS:
            issues.append(
                ValidationIssue("NODE_KIND", f"Unknown node kind '{node.kind}'.", node.id)
            )
        if node.kind == KIND_ROOT:
            if node.capacity is None or not 0 <= node.capacity <= 3:
                issues.append(
                    ValidationIssue(
                        "ROOT_CAPACITY", "Root capacity must be an integer from 0 to 3.", node.id
                    )
                )
        elif node.kind == KIND_TRIGGER:
            if node.capacity is None or not 0 <= node.capacity <= 4:
                issues.append(
                    ValidationIssue(
                        "TRIGGER_CAPACITY",
                        "Trigger capacity must be an integer from 0 to 4.",
                        node.id,
                    )
                )

    parent_edges: dict[str, list[LayoutEdge]] = {}
    child_edges: dict[str, list[LayoutEdge]] = {}
    occupied_slots: set[tuple[str, str, int]] = set()
    edge_ids: set[str] = set()

    for edge in parsed.edges:
        if edge.id in edge_ids:
            issues.append(ValidationIssue("DUPLICATE_EDGE", "Duplicate edge.", edge.id))
        edge_ids.add(edge.id)
        if edge.port not in PORT_KINDS:
            issues.append(
                ValidationIssue("PORT_KIND", f"Unknown port '{edge.port}'.", edge.id)
            )
        if edge.parent != BOOK_ID and edge.parent not in nodes:
            issues.append(ValidationIssue("MISSING_PARENT", "Parent node does not exist.", edge.id))
        if edge.child not in nodes:
            issues.append(ValidationIssue("MISSING_CHILD", "Child node does not exist.", edge.id))
        slot_key = (edge.parent, edge.port, edge.slot)
        if slot_key in occupied_slots:
            issues.append(
                ValidationIssue("DUPLICATE_SLOT", "Parent port slot is already occupied.", edge.id)
            )
        occupied_slots.add(slot_key)
        parent_edges.setdefault(edge.parent, []).append(edge)
        child_edges.setdefault(edge.child, []).append(edge)

    for child_id, incoming in child_edges.items():
        if len(incoming) > 1:
            issues.append(
                ValidationIssue("MULTIPLE_PARENTS", "Node has more than one parent.", child_id)
            )

    for node_id in nodes:
        if len(child_edges.get(node_id, [])) == 0:
            issues.append(ValidationIssue("ORPHAN", "Node is not connected to a parent.", node_id))

    book_edges = parent_edges.get(BOOK_ID, [])
    if len(book_edges) > 4:
        issues.append(ValidationIssue("ROOT_LIMIT", "Spell book can carry at most four roots."))

    for edge in parsed.edges:
        parent = nodes.get(edge.parent)
        child = nodes.get(edge.child)
        if child is None or (parent is None and edge.parent != BOOK_ID):
            continue
        if edge.parent == BOOK_ID:
            valid = (
                edge.port == PORT_BOOK_ROOT
                and 0 <= edge.slot <= 3
                and child.kind == KIND_ROOT
            )
            if not valid:
                issues.append(
                    ValidationIssue(
                        "BOOK_EDGE",
                        "Book edges require book_root slot 0..3 and a root child.",
                        edge.id,
                    )
                )
            continue

        valid = False
        if parent.kind == KIND_ROOT:
            valid = (
                edge.port == PORT_ROOT_CORES
                and 0 <= edge.slot <= 2
                and child.kind == KIND_CORE
            )
        elif parent.kind == KIND_CORE:
            if edge.port == PORT_CORE_BEHAVIOR:
                valid = edge.slot == 0 and child.kind == KIND_BEHAVIOR
            elif edge.port == PORT_CORE_RESULTS:
                valid = 0 <= edge.slot <= 1 and child.kind in {KIND_RESULT, KIND_TRIGGER}
        elif parent.kind == KIND_TRIGGER:
            capacity = parent.capacity if parent.capacity is not None else -1
            valid = (
                edge.port == PORT_TRIGGER_CORES
                and 0 <= edge.slot < capacity
                and child.kind == KIND_CORE
            )
        if not valid:
            issues.append(
                ValidationIssue(
                    "INCOMPATIBLE_EDGE",
                    f"Illegal {parent.kind} -> {child.kind} edge for port {edge.port}[{edge.slot}].",
                    edge.id,
                )
            )

    for node in parsed.nodes:
        outgoing = parent_edges.get(node.id, [])
        if node.kind == KIND_ROOT:
            core_edges = [edge for edge in outgoing if edge.port == PORT_ROOT_CORES]
            capacity = node.capacity if node.capacity is not None else -1
            if len(core_edges) > capacity:
                issues.append(
                    ValidationIssue("ROOT_OVER_CAPACITY", "Root Core capacity exceeded.", node.id)
                )
        elif node.kind == KIND_TRIGGER:
            core_edges = [edge for edge in outgoing if edge.port == PORT_TRIGGER_CORES]
            capacity = node.capacity if node.capacity is not None else -1
            if len(core_edges) > capacity:
                issues.append(
                    ValidationIssue(
                        "TRIGGER_OVER_CAPACITY", "Trigger Core capacity exceeded.", node.id
                    )
                )
        elif node.kind == KIND_CORE:
            behavior_count = sum(edge.port == PORT_CORE_BEHAVIOR for edge in outgoing)
            result_count = sum(edge.port == PORT_CORE_RESULTS for edge in outgoing)
            if behavior_count > 1:
                issues.append(
                    ValidationIssue("BEHAVIOR_LIMIT", "Core can carry one Behavior.", node.id)
                )
            if result_count > 2:
                issues.append(
                    ValidationIssue("RESULT_LIMIT", "Core can carry two result-class nodes.", node.id)
                )
        elif node.kind in {KIND_BEHAVIOR, KIND_RESULT} and outgoing:
            issues.append(
                ValidationIssue("LEAF_HAS_CHILDREN", "Behavior and Result must be leaves.", node.id)
            )

    adjacency: dict[str, list[str]] = {node_id: [] for node_id in nodes}
    for edge in parsed.edges:
        if edge.parent in adjacency and edge.child in nodes:
            adjacency[edge.parent].append(edge.child)

    colors: dict[str, int] = {node_id: 0 for node_id in nodes}

    def visit_cycle(node_id: str) -> None:
        colors[node_id] = 1
        for child_id in adjacency[node_id]:
            if colors[child_id] == 0:
                visit_cycle(child_id)
            elif colors[child_id] == 1:
                issues.append(
                    ValidationIssue("CYCLE", "Graph contains a directed cycle.", child_id)
                )
        colors[node_id] = 2

    for node_id in sorted(nodes):
        if colors[node_id] == 0:
            visit_cycle(node_id)

    reachable: set[str] = set()

    def mark_reachable(node_id: str, trigger_depth: int, stack: set[str]) -> None:
        if node_id in stack or node_id not in nodes:
            return
        reachable.add(node_id)
        node = nodes[node_id]
        next_depth = trigger_depth + (1 if node.kind == KIND_TRIGGER else 0)
        if next_depth > MAX_TRIGGER_DEPTH:
            issues.append(
                ValidationIssue(
                    "TRIGGER_DEPTH",
                    f"Trigger nesting depth exceeds {MAX_TRIGGER_DEPTH}.",
                    node_id,
                )
            )
        next_stack = set(stack)
        next_stack.add(node_id)
        for edge in sorted(parent_edges.get(node_id, []), key=_edge_sort_key):
            mark_reachable(edge.child, next_depth, next_stack)

    for edge in sorted(book_edges, key=_edge_sort_key):
        mark_reachable(edge.child, 0, set())
    for node_id in sorted(set(nodes) - reachable):
        issues.append(
            ValidationIssue("UNREACHABLE", "Node is not reachable from the spell book.", node_id)
        )

    unique: dict[tuple[str, str, str], ValidationIssue] = {}
    for issue in issues:
        unique[(issue.code, issue.message, issue.subject)] = issue
    return sorted(unique.values(), key=lambda item: (item.code, item.subject, item.message))


def _virtual_slot_id(parent: str, port: str, slot: int) -> str:
    return f"@slot:{parent}:{port}:{slot}"


def _slot_label(port: str, slot: int) -> str:
    if port == PORT_BOOK_ROOT:
        return f"Root slot {slot + 1}"
    if port in {PORT_ROOT_CORES, PORT_TRIGGER_CORES}:
        return f"Core slot {slot + 1}"
    if port == PORT_CORE_BEHAVIOR:
        return "Behavior slot"
    if port == PORT_CORE_RESULTS:
        return f"Result slot {slot + 1}"
    return f"Slot {slot + 1}"


def _slot_kind(port: str) -> str:
    if port == PORT_BOOK_ROOT:
        return KIND_ROOT
    if port in {PORT_ROOT_CORES, PORT_TRIGGER_CORES}:
        return KIND_CORE
    if port == PORT_CORE_BEHAVIOR:
        return KIND_BEHAVIOR
    if port == PORT_CORE_RESULTS:
        return KIND_RESULT
    raise ValueError(f"Port '{port}' cannot produce a display slot.")


def _node_slot_specs(node: LayoutNode) -> tuple[tuple[str, int], ...]:
    if node.is_virtual:
        return ()
    if node.kind == KIND_ROOT:
        capacity = node.capacity if node.capacity is not None else 0
        return tuple((PORT_ROOT_CORES, slot) for slot in range(capacity))
    if node.kind == KIND_CORE:
        return (
            (PORT_CORE_BEHAVIOR, 0),
            (PORT_CORE_RESULTS, 0),
            (PORT_CORE_RESULTS, 1),
        )
    if node.kind == KIND_TRIGGER:
        capacity = node.capacity if node.capacity is not None else 0
        return tuple((PORT_TRIGGER_CORES, slot) for slot in range(capacity))
    return ()


def _expand_display_graph(graph: LayoutGraph) -> LayoutGraph:
    """Add deterministic view-only slots without changing the source graph."""

    incoming = {edge.child: edge for edge in graph.edges}
    nodes: dict[str, LayoutNode] = {}
    for source in graph.nodes:
        edge = incoming.get(source.id)
        nodes[source.id] = LayoutNode(
            source.id,
            source.kind,
            source.label,
            source.capacity,
            False,
            edge.parent if edge is not None else "",
            edge.port if edge is not None else "",
            edge.slot if edge is not None else -1,
        )

    edges: dict[tuple[str, str, int], LayoutEdge] = {
        (edge.parent, edge.port, edge.slot): LayoutEdge(
            edge.parent, edge.child, edge.port, edge.slot, False
        )
        for edge in graph.edges
    }

    def add_virtual(parent: str, port: str, slot: int) -> None:
        key = (parent, port, slot)
        if key in edges:
            return
        node_id = _virtual_slot_id(parent, port, slot)
        nodes[node_id] = LayoutNode(
            node_id,
            _slot_kind(port),
            _slot_label(port, slot),
            None,
            True,
            parent,
            port,
            slot,
        )
        edges[key] = LayoutEdge(parent, node_id, port, slot, True)

    for slot in range(4):
        add_virtual(BOOK_ID, PORT_BOOK_ROOT, slot)
    for node in sorted(tuple(nodes.values()), key=lambda item: item.id):
        if node.is_virtual:
            continue
        for port, slot in _node_slot_specs(node):
            add_virtual(node.id, port, slot)

    return LayoutGraph(
        graph.version,
        tuple(sorted(nodes.values(), key=lambda item: item.id)),
        tuple(sorted(edges.values(), key=lambda item: _edge_sort_key(item) + (item.parent,))),
    )


def _edge_sort_key(edge: LayoutEdge) -> tuple[int, int, str]:
    port_order = {
        PORT_BOOK_ROOT: 0,
        PORT_ROOT_CORES: 1,
        PORT_CORE_BEHAVIOR: 2,
        PORT_CORE_RESULTS: 3,
        PORT_TRIGGER_CORES: 4,
    }
    return (port_order.get(edge.port, 99), edge.slot, edge.child)


def _translate_point(point: Point, dx: int, dy: int) -> Point:
    return (point[0] + dx, point[1] + dy)


def _transform_point(point: Point, slot: int) -> Point:
    x, y = point
    if slot == 0:  # north
        return (-y, x)
    if slot == 1:  # east
        return (x, y)
    if slot == 2:  # south
        return (y, -x)
    if slot == 3:  # west
        return (-x, -y)
    raise ValueError(f"Invalid root slot {slot}.")


def _book_endpoint(slot: int) -> Point:
    return {
        0: (0, 2),
        1: (2, 0),
        2: (0, -2),
        3: (-2, 0),
    }[slot]


def _node_rect_units2(point: Point, geometry: LayoutGeometry) -> tuple[int, int, int, int]:
    center_x = point[0] * geometry.pitch_units
    center_y = point[1] * geometry.pitch_units
    half_span = geometry.token_units
    return (
        center_x - half_span,
        center_y - half_span,
        center_x + half_span,
        center_y + half_span,
    )


def _book_rect_units2(geometry: LayoutGeometry) -> tuple[int, int, int, int]:
    half_span = 3 * geometry.token_units + 2 * geometry.channel_units
    return (-half_span, -half_span, half_span, half_span)


def _route_full_points(
    positions: Mapping[str, Point], route: EdgeRoute
) -> tuple[Point, ...]:
    start = (
        _book_endpoint(route.edge.slot)
        if route.edge.parent == BOOK_ID
        else positions[route.edge.parent]
    )
    end = positions[route.edge.child]
    return (start, *route.track_points, end)


def _route_polyline(
    positions: Mapping[str, Point], route: EdgeRoute
) -> tuple[Point, ...]:
    points = _route_full_points(positions, route)
    if len(points) <= 2:
        return points
    result = [points[0]]
    for index in range(1, len(points) - 1):
        previous = result[-1]
        current = points[index]
        following = points[index + 1]
        first_direction = (current[0] - previous[0], current[1] - previous[1])
        second_direction = (following[0] - current[0], following[1] - current[1])
        if first_direction[0] * second_direction[1] != first_direction[1] * second_direction[0]:
            result.append(current)
    result.append(points[-1])
    return tuple(result)


def _route_segments(
    positions: Mapping[str, Point], route: EdgeRoute
) -> tuple[tuple[Point, Point], ...]:
    polyline = _route_polyline(positions, route)
    return tuple(zip(polyline, polyline[1:]))


def _translate_fragment(fragment: Fragment, dx: int, dy: int) -> Fragment:
    return Fragment(
        fragment.root_id,
        {
            node_id: _translate_point(point, dx, dy)
            for node_id, point in fragment.positions.items()
        },
        {
            edge_id: EdgeRoute(
                route.edge,
                route.net_id,
                tuple(_translate_point(point, dx, dy) for point in route.track_points),
            )
            for edge_id, route in fragment.routes.items()
        },
    )


def _rotate_fragment(fragment: Fragment, slot: int) -> Fragment:
    return Fragment(
        fragment.root_id,
        {
            node_id: _transform_point(point, slot)
            for node_id, point in fragment.positions.items()
        },
        {
            edge_id: EdgeRoute(
                route.edge,
                route.net_id,
                tuple(_transform_point(point, slot) for point in route.track_points),
            )
            for edge_id, route in fragment.routes.items()
        },
    )


def _merge_fragment(target: Fragment, source: Fragment) -> None:
    target.positions.update(source.positions)
    target.routes.update(source.routes)


def _stack_shifts(fragments: Sequence[Fragment]) -> list[int]:
    if not fragments:
        return []
    shifts: list[int] = []
    cursor_max = 0
    placed_min = 0
    placed_max = 0
    for index, fragment in enumerate(fragments):
        _, min_y, _, max_y = fragment.bbox
        raw_shift = cursor_max - max_y
        shift = raw_shift if raw_shift % 2 == 0 else raw_shift - 1
        shifts.append(shift)
        current_min = min_y + shift
        current_max = max_y + shift
        if index == 0:
            placed_min, placed_max = current_min, current_max
        else:
            placed_min = min(placed_min, current_min)
            placed_max = max(placed_max, current_max)
        cursor_max = current_min - 1
    raw_center = -math.floor((placed_min + placed_max) / 2)
    center_shift = raw_center if raw_center % 2 == 0 else raw_center - 1
    return [shift + center_shift for shift in shifts]


def _bus_path(child_y: int) -> tuple[Point, ...]:
    points: list[Point] = [(1, 0)]
    if child_y:
        step = 1 if child_y > 0 else -1
        points.extend((1, y) for y in range(step, child_y + step, step))
    return tuple(points)


def _side_path(child_y: int) -> tuple[Point, ...]:
    if child_y == 0:
        raise ValueError("Side child must not be on the center line.")
    step = 1 if child_y > 0 else -1
    points = [(0, step), (1, step)]
    points.extend((1, y) for y in range(step * 2, child_y + step, step))
    return tuple(points)


def _straight_path() -> tuple[Point, ...]:
    return ((1, 0),)


def _ceil_even(value: int) -> int:
    return value if value % 2 == 0 else value + 1


def _floor_even(value: int) -> int:
    return value if value % 2 == 0 else value - 1


def _build_fragment(
    node_id: str,
    nodes: Mapping[str, LayoutNode],
    children: Mapping[str, Sequence[LayoutEdge]],
) -> Fragment:
    node = nodes[node_id]
    outgoing = sorted(children.get(node_id, ()), key=_edge_sort_key)
    fragment = Fragment(node_id, {node_id: (0, 0)}, {})
    if not outgoing:
        return fragment

    if node.kind in {KIND_ROOT, KIND_TRIGGER}:
        child_fragments = [
            _build_fragment(edge.child, nodes, children) for edge in outgoing
        ]
        shifts = _stack_shifts(child_fragments)
        net_id = f"{node_id}:{edge_port_group(node.kind)}"
        for edge, child_fragment, dy in zip(outgoing, child_fragments, shifts, strict=True):
            placed = _translate_fragment(child_fragment, 2, dy)
            _merge_fragment(fragment, placed)
            fragment.routes[edge.id] = EdgeRoute(edge, net_id, _bus_path(dy))
        return fragment

    if node.kind != KIND_CORE:
        return fragment

    edge_by_key = {(edge.port, edge.slot): edge for edge in outgoing}
    behavior_edge = edge_by_key.get((PORT_CORE_BEHAVIOR, 0))
    if behavior_edge is not None:
        child_fragment = _build_fragment(behavior_edge.child, nodes, children)
        _merge_fragment(fragment, _translate_fragment(child_fragment, 2, 0))
        fragment.routes[behavior_edge.id] = EdgeRoute(
            behavior_edge, f"{node_id}:behavior", _straight_path()
        )

    result_zero = edge_by_key.get((PORT_CORE_RESULTS, 0))
    if result_zero is not None:
        child_fragment = _build_fragment(result_zero.child, nodes, children)
        _, child_min_y, _, _ = child_fragment.bbox
        dy = _ceil_even(2 - child_min_y)
        _merge_fragment(fragment, _translate_fragment(child_fragment, 2, dy))
        fragment.routes[result_zero.id] = EdgeRoute(
            result_zero, f"{node_id}:result:0", _side_path(dy)
        )

    result_one = edge_by_key.get((PORT_CORE_RESULTS, 1))
    if result_one is not None:
        child_fragment = _build_fragment(result_one.child, nodes, children)
        _, _, _, child_max_y = child_fragment.bbox
        dy = _floor_even(-2 - child_max_y)
        _merge_fragment(fragment, _translate_fragment(child_fragment, 2, dy))
        fragment.routes[result_one.id] = EdgeRoute(
            result_one, f"{node_id}:result:1", _side_path(dy)
        )
    return fragment


def edge_port_group(node_kind: str) -> str:
    if node_kind == KIND_ROOT:
        return "root_cores"
    if node_kind == KIND_TRIGGER:
        return "trigger_cores"
    raise ValueError(f"Node kind '{node_kind}' has no shared Core-child net.")


def _minimum_distances(
    fragments: Mapping[int, Fragment], choices: Mapping[str, int]
) -> dict[int, int]:
    distances = {slot: 4 for slot in fragments}

    def push(slot: int, value: int) -> None:
        distances[slot] = max(distances[slot], _ceil_even(value))

    def bbox(slot: int) -> tuple[int, int, int, int]:
        return fragments[slot].bbox

    if 0 in fragments and 1 in fragments:  # north/east
        n_min_x, n_min_y, n_max_x, _ = bbox(0)
        e_min_x, _, _, e_max_y = bbox(1)
        if choices["ne"] == 0:  # push north above east
            push(0, e_max_y - n_min_y + 1)
        else:  # push east beyond north
            push(1, n_max_x - e_min_x + 1)
    if 0 in fragments and 3 in fragments:  # north/west
        n_min_x, n_min_y, _, _ = bbox(0)
        _, _, w_max_x, w_max_y = bbox(3)
        if choices["nw"] == 0:
            push(0, w_max_y - n_min_y + 1)
        else:
            push(3, w_max_x - n_min_x + 1)
    if 2 in fragments and 1 in fragments:  # south/east
        _, _, s_max_x, s_max_y = bbox(2)
        e_min_x, e_min_y, _, _ = bbox(1)
        if choices["se"] == 0:  # push south below east
            push(2, s_max_y - e_min_y + 1)
        else:
            push(1, s_max_x - e_min_x + 1)
    if 2 in fragments and 3 in fragments:  # south/west
        s_min_x, _, _, s_max_y = bbox(2)
        _, w_min_y, w_max_x, _ = bbox(3)
        if choices["sw"] == 0:
            push(2, s_max_y - w_min_y + 1)
        else:
            push(3, w_max_x - s_min_x + 1)
    return distances


def _root_anchor(slot: int, distance: int) -> Point:
    return {
        0: (0, distance),
        1: (distance, 0),
        2: (0, -distance),
        3: (-distance, 0),
    }[slot]


def _book_route(edge: LayoutEdge, distance: int) -> EdgeRoute:
    if edge.slot not in ROOT_DIRECTIONS:
        raise ValueError(f"Invalid book root slot {edge.slot}.")
    if distance < 4 or distance % 2 != 0:
        raise ValueError("Root distance must be an even track coordinate of at least 4.")

    canonical: list[Point] = [(3, 0)]
    if distance > 4:
        canonical.append((3, 1))
        canonical.extend((value, 1) for value in range(4, distance))
        canonical.append((distance - 1, 0))
    points = tuple(_transform_point(point, edge.slot) for point in canonical)
    return EdgeRoute(edge, f"book:root:{edge.slot}", points)


def _compose_candidate(
    fragments: Mapping[int, Fragment],
    book_edges: Mapping[int, LayoutEdge],
    distances: Mapping[int, int],
) -> tuple[dict[str, Point], dict[str, EdgeRoute]]:
    positions: dict[str, Point] = {}
    routes: dict[str, EdgeRoute] = {}
    for slot in sorted(fragments):
        anchor = _root_anchor(slot, distances[slot])
        placed = _translate_fragment(fragments[slot], anchor[0], anchor[1])
        positions.update(placed.positions)
        routes.update(placed.routes)
        book_route = _book_route(book_edges[slot], distances[slot])
        routes[book_route.edge.id] = book_route
    return positions, routes


def _manhattan(a: Point, b: Point) -> int:
    return abs(a[0] - b[0]) + abs(a[1] - b[1])


def _path_bends(cells: Sequence[Point]) -> int:
    if len(cells) < 3:
        return 0
    bends = 0
    previous_direction = (cells[1][0] - cells[0][0], cells[1][1] - cells[0][1])
    for index in range(2, len(cells)):
        direction = (
            cells[index][0] - cells[index - 1][0],
            cells[index][1] - cells[index - 1][1],
        )
        if direction != previous_direction:
            bends += 1
        previous_direction = direction
    return bends


def inspect_layout(
    graph: LayoutGraph,
    positions: Mapping[str, Point],
    routes: Mapping[str, EdgeRoute],
) -> list[ValidationIssue]:
    parsed = _coerce_graph(graph)
    display_graph = (
        parsed if any(node.is_virtual for node in parsed.nodes) else _expand_display_graph(parsed)
    )
    issues: list[ValidationIssue] = []
    nodes = {node.id: node for node in display_graph.nodes}
    position_owner: dict[Point, str] = {}
    for node_id, point in positions.items():
        if point[0] % 2 != 0 or point[1] % 2 != 0:
            issues.append(
                ValidationIssue(
                    "NODE_OFF_PLACEMENT_GRID",
                    f"Node '{node_id}' is not centered on an even/even placement coordinate.",
                    node_id,
                )
            )
        other = position_owner.get(point)
        if other is not None:
            issues.append(
                ValidationIssue(
                    "NODE_OVERLAP", f"Nodes '{other}' and '{node_id}' share cell {point}."
                )
            )
        position_owner[point] = node_id
        if point in BOOK_TRACK_POINTS:
            issues.append(
                ValidationIssue("NODE_ON_BOOK", f"Node '{node_id}' overlaps the spell book.")
            )

    line_nets: dict[Point, set[str]] = {}
    for edge_id, route in routes.items():
        if not route.track_points:
            issues.append(ValidationIssue("EMPTY_PATH", "Edge has no channel point.", edge_id))
            continue
        if len(set(route.track_points)) != len(route.track_points):
            issues.append(ValidationIssue("SELF_OVERLAP", "Edge path revisits a cell.", edge_id))
        full_points = _route_full_points(positions, route)
        for first, second in zip(full_points, full_points[1:]):
            if _manhattan(first, second) != 1:
                issues.append(
                    ValidationIssue(
                        "NON_ORTHOGONAL", f"Path step {first} -> {second} is not orthogonal.", edge_id
                    )
                )
        for point in route.track_points:
            if point[0] % 2 == 0 and point[1] % 2 == 0:
                issues.append(
                    ValidationIssue(
                        "LINE_OFF_CHANNEL",
                        f"Track point {point} occupies a token placement center.",
                        edge_id,
                    )
                )
            if point in position_owner:
                issues.append(
                    ValidationIssue(
                        "LINE_ON_NODE",
                        f"Line cell {point} overlaps node '{position_owner[point]}'.",
                        edge_id,
                    )
                )
            if point in BOOK_TRACK_POINTS:
                issues.append(
                    ValidationIssue("LINE_ON_BOOK", f"Track point {point} overlaps book.", edge_id)
                )
            line_nets.setdefault(point, set()).add(route.net_id)

        child_point = positions.get(route.edge.child)
        if child_point is None or _manhattan(route.track_points[-1], child_point) != 1:
            issues.append(
                ValidationIssue("CHILD_ENDPOINT", "Path does not end next to its child.", edge_id)
            )
        if route.edge.parent == BOOK_ID:
            if _manhattan(route.track_points[0], _book_endpoint(route.edge.slot)) != 1:
                issues.append(
                    ValidationIssue("BOOK_ENDPOINT", "Book path does not start at book boundary.", edge_id)
                )
        else:
            parent_point = positions.get(route.edge.parent)
            if parent_point is None or _manhattan(route.track_points[0], parent_point) != 1:
                issues.append(
                    ValidationIssue("PARENT_ENDPOINT", "Path does not start next to parent.", edge_id)
                )

    for point, nets in line_nets.items():
        if len(nets) > 1:
            issues.append(
                ValidationIssue(
                    "NET_OVERLAP",
                    f"Unrelated nets {sorted(nets)} share or cross at channel point {point}.",
                )
            )

    expected_edges = {edge.id for edge in display_graph.edges}
    actual_edges = set(routes)
    for edge_id in sorted(expected_edges - actual_edges):
        issues.append(ValidationIssue("MISSING_ROUTE", "Edge was not routed.", edge_id))
    for edge_id in sorted(actual_edges - expected_edges):
        issues.append(ValidationIssue("EXTRA_ROUTE", "Route has no graph edge.", edge_id))
    for node_id in sorted(nodes):
        if node_id not in positions:
            issues.append(ValidationIssue("MISSING_POSITION", "Node was not positioned.", node_id))
    for node_id in sorted(set(positions) - set(nodes)):
        issues.append(ValidationIssue("EXTRA_POSITION", "Position has no display node.", node_id))
    return sorted(issues, key=lambda item: (item.code, item.subject, item.message))


def _compute_metrics(
    positions: Mapping[str, Point],
    routes: Mapping[str, EdgeRoute],
    geometry: LayoutGeometry,
    display_nodes: Mapping[str, LayoutNode],
) -> LayoutMetrics:
    all_points = set(BOOK_TRACK_POINTS)
    all_points.update(positions.values())
    line_owners: dict[Point, list[str]] = {}
    unique_segments: set[tuple[Point, Point]] = set()
    for route in routes.values():
        all_points.update(route.track_points)
        for point in route.track_points:
            line_owners.setdefault(point, []).append(route.edge.id)
        for first, second in zip(
            _route_full_points(positions, route),
            _route_full_points(positions, route)[1:],
        ):
            unique_segments.add(tuple(sorted((first, second))))
    xs = [point[0] for point in all_points]
    ys = [point[1] for point in all_points]
    bbox = (min(xs), min(ys), max(xs), max(ys))
    width = bbox[2] - bbox[0] + 1
    height = bbox[3] - bbox[1] + 1
    bbox_area = width * height
    placement_xs = [-1, 0, 1, *(point[0] // 2 for point in positions.values())]
    placement_ys = [-1, 0, 1, *(point[1] // 2 for point in positions.values())]
    placement_bbox = (
        min(placement_xs),
        min(placement_ys),
        max(placement_xs),
        max(placement_ys),
    )

    physical_rects = [_book_rect_units2(geometry)]
    physical_rects.extend(_node_rect_units2(point, geometry) for point in positions.values())
    for point in line_owners:
        center_x = point[0] * geometry.pitch_units
        center_y = point[1] * geometry.pitch_units
        half_channel = geometry.channel_units
        physical_rects.append(
            (
                center_x - half_channel,
                center_y - half_channel,
                center_x + half_channel,
                center_y + half_channel,
            )
        )
    physical_bbox = (
        min(rect[0] for rect in physical_rects),
        min(rect[1] for rect in physical_rects),
        max(rect[2] for rect in physical_rects),
        max(rect[3] for rect in physical_rects),
    )
    physical_width = physical_bbox[2] - physical_bbox[0]
    physical_height = physical_bbox[3] - physical_bbox[1]
    physical_area = physical_width * physical_height
    real_rects = [_book_rect_units2(geometry)]
    real_rects.extend(
        _node_rect_units2(positions[node_id], geometry)
        for node_id, node in display_nodes.items()
        if not node.is_virtual
    )
    real_bbox = (
        min(rect[0] for rect in real_rects),
        min(rect[1] for rect in real_rects),
        max(rect[2] for rect in real_rects),
        max(rect[3] for rect in real_rects),
    )
    real_area = (real_bbox[2] - real_bbox[0]) * (real_bbox[3] - real_bbox[1])
    max_radius = max(
        abs(x) + abs(y)
        for rect in physical_rects
        for x in (rect[0], rect[2])
        for y in (rect[1], rect[3])
    )
    north = max(0, physical_bbox[3])
    south = max(0, -physical_bbox[1])
    east = max(0, physical_bbox[2])
    west = max(0, -physical_bbox[0])
    imbalance = abs(north - south) + abs(east - west)
    shared_count = sum(len(owners) > 1 for owners in line_owners.values())
    route_length = len(unique_segments) * geometry.pitch_units
    bend_count = sum(
        max(0, len(_route_polyline(positions, route)) - 2)
        for route in routes.values()
    )
    score = (physical_area, max_radius, imbalance, route_length, bend_count)
    return LayoutMetrics(
        placement_bbox,
        bbox,
        bbox_area,
        physical_bbox,
        physical_area,
        real_bbox,
        real_area,
        max_radius,
        imbalance,
        len(line_owners),
        shared_count,
        route_length,
        bend_count,
        score,
    )


def layout_graph(
    graph: LayoutGraph | Mapping[str, Any],
    geometry: LayoutGeometry | None = None,
) -> LayoutResult:
    """Validate and fully recompute a deterministic orthogonal layout."""

    resolved_geometry = geometry or LayoutGeometry()
    try:
        parsed = _coerce_graph(graph)
    except (TypeError, ValueError) as exc:
        raise GraphValidationError([ValidationIssue("FORMAT", str(exc))]) from exc
    validation = validate_graph(parsed)
    if validation:
        raise GraphValidationError(validation)

    display_graph = _expand_display_graph(parsed)
    nodes = {node.id: node for node in display_graph.nodes}
    children: dict[str, list[LayoutEdge]] = {}
    for edge in display_graph.edges:
        children.setdefault(edge.parent, []).append(edge)

    book_edges = {
        edge.slot: edge for edge in children.get(BOOK_ID, [])
    }
    oriented_fragments: dict[int, Fragment] = {}
    for slot, edge in sorted(book_edges.items()):
        canonical = _build_fragment(edge.child, nodes, children)
        oriented_fragments[slot] = _rotate_fragment(canonical, slot)

    active_pairs = []
    if 0 in oriented_fragments and 1 in oriented_fragments:
        active_pairs.append("ne")
    if 0 in oriented_fragments and 3 in oriented_fragments:
        active_pairs.append("nw")
    if 2 in oriented_fragments and 1 in oriented_fragments:
        active_pairs.append("se")
    if 2 in oriented_fragments and 3 in oriented_fragments:
        active_pairs.append("sw")

    best: tuple[tuple[Any, ...], LayoutResult] | None = None
    last_issues: list[ValidationIssue] = []
    for bits in itertools.product((0, 1), repeat=len(active_pairs)):
        choices = dict(zip(active_pairs, bits, strict=True))
        distances = _minimum_distances(oriented_fragments, choices)
        positions, routes = _compose_candidate(
            oriented_fragments, book_edges, distances
        )
        issues = inspect_layout(display_graph, positions, routes)
        if issues:
            last_issues = issues
            continue
        metrics = _compute_metrics(positions, routes, resolved_geometry, nodes)
        coordinate_tie_break = tuple(
            (node_id, point[0], point[1]) for node_id, point in sorted(positions.items())
        )
        distance_tie_break = tuple(sorted(distances.items()))
        full_score: tuple[Any, ...] = (
            *metrics.score,
            coordinate_tie_break,
            distance_tie_break,
        )
        result = LayoutResult(
            dict(sorted(nodes.items())),
            dict(sorted(positions.items())),
            dict(sorted(routes.items())),
            {slot: distance // 2 for slot, distance in sorted(distances.items())},
            metrics,
            resolved_geometry,
            len(parsed.nodes),
            sum(node.is_virtual for node in display_graph.nodes),
            (),
        )
        if best is None or full_score < best[0]:
            best = (full_score, result)

    if best is None:
        if not last_issues:
            last_issues = [
                ValidationIssue("NO_LAYOUT", "No global arm separation candidate was feasible.")
            ]
        raise LayoutInvariantError(last_issues)
    return best[1]


def render_layout(
    graph: LayoutGraph | Mapping[str, Any],
    result: LayoutResult,
    output_dir: str | Path,
    base_name: str = "spell_graph",
) -> dict[str, Path]:
    """Render PNG/SVG and write the canonical JSON layout report."""

    _coerce_graph(graph)
    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)

    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    from matplotlib.patches import Patch, Rectangle

    geometry = result.geometry
    min_x2, min_y2, max_x2, max_y2 = result.metrics.physical_bbox_units2
    min_x, min_y, max_x, max_y = (
        min_x2 / 2,
        min_y2 / 2,
        max_x2 / 2,
        max_y2 / 2,
    )
    padding = geometry.pitch_units
    width = max_x - min_x + padding * 2
    height = max_y - min_y + padding * 2
    figure_width = min(32.0, max(7.0, width * 0.11))
    figure_height = min(32.0, max(7.0, height * 0.11))
    fig, axis = plt.subplots(figsize=(figure_width, figure_height), dpi=160)
    axis.set_aspect("equal")
    axis.set_xlim(min_x - padding, max_x + padding)
    axis.set_ylim(min_y - padding, max_y + padding)
    placement_bbox = result.metrics.placement_bbox
    axis.set_xticks(
        [value * geometry.pitch_units for value in range(placement_bbox[0] - 1, placement_bbox[2] + 2)]
    )
    axis.set_yticks(
        [value * geometry.pitch_units for value in range(placement_bbox[1] - 1, placement_bbox[3] + 2)]
    )
    axis.grid(True, color="#e2e5ec", linewidth=0.4, zorder=0)
    axis.tick_params(labelsize=6)

    palette = ["#5268a6", "#8c5aa8", "#2d8c87", "#b56a3b", "#627d3f", "#a64f63"]
    net_colors: dict[str, str] = {}
    for route in result.routes.values():
        if route.net_id not in net_colors:
            digest = hashlib.sha256(route.net_id.encode("utf-8")).digest()
            net_colors[route.net_id] = palette[digest[0] % len(palette)]
        color = net_colors[route.net_id]
        polyline = _route_polyline(result.positions, route)
        points = [
            (
                point[0] * geometry.pitch_units / 2,
                point[1] * geometry.pitch_units / 2,
            )
            for point in polyline
        ]
        axis.plot(
            [point[0] for point in points],
            [point[1] for point in points],
            color=color,
            linewidth=max(1.2, geometry.channel_units * 1.8),
            solid_capstyle="round",
            solid_joinstyle="round",
            alpha=0.72 if route.edge.is_virtual else 1.0,
            linestyle="--" if route.edge.is_virtual else "-",
            zorder=2,
        )

    book_rect_x2 = _book_rect_units2(geometry)
    book_x = book_rect_x2[0] / 2
    book_y = book_rect_x2[1] / 2
    book_width = (book_rect_x2[2] - book_rect_x2[0]) / 2
    book_height = (book_rect_x2[3] - book_rect_x2[1]) / 2
    axis.add_patch(
        Rectangle(
            (book_x, book_y),
            book_width,
            book_height,
            facecolor="#f3c969",
            edgecolor="#5b4319",
            linewidth=2.0,
            zorder=6,
        )
    )
    axis.text(0, 0, "SPELL\nBOOK", ha="center", va="center", fontsize=8, weight="bold", zorder=7)

    kind_colors = {
        KIND_ROOT: "#7b61a8",
        KIND_CORE: "#d65f5f",
        KIND_BEHAVIOR: "#5b87c5",
        KIND_RESULT: "#59a76f",
        KIND_TRIGGER: "#d69342",
    }
    for node_id, (x, y) in sorted(result.positions.items()):
        node = result.display_nodes[node_id]
        center_x = x * geometry.pitch_units / 2
        center_y = y * geometry.pitch_units / 2
        facecolor = "#f5f6f8" if node.is_virtual else kind_colors[node.kind]
        edgecolor = kind_colors[node.kind] if node.is_virtual else "#202533"
        axis.add_patch(
            Rectangle(
                (
                    center_x - geometry.token_units / 2,
                    center_y - geometry.token_units / 2,
                ),
                geometry.token_units,
                geometry.token_units,
                facecolor=facecolor,
                edgecolor=edgecolor,
                linewidth=1.15 if node.is_virtual else 1.0,
                linestyle="--" if node.is_virtual else "-",
                zorder=5,
            )
        )
        text = node.label or node.id
        if len(text) > 13:
            text = text[:11] + ".."
        axis.text(
            center_x,
            center_y,
            text,
            ha="center",
            va="center",
            fontsize=4.8,
            color="#333844" if node.is_virtual else "white",
            zorder=7,
        )

    legend_handles = [
        Patch(facecolor="#f3c969", edgecolor="#5b4319", label="Spell Book"),
        *[
            Patch(facecolor=color, edgecolor="#202533", label=kind.title())
            for kind, color in kind_colors.items()
        ],
        Patch(facecolor="#f5f6f8", edgecolor="#777f8f", linestyle="--", label="Virtual slot"),
    ]
    axis.legend(handles=legend_handles, loc="upper right", fontsize=6, framealpha=0.9)
    axis.set_title(
        f"{base_name} | real={result.real_node_count} virtual={result.virtual_slot_count} "
        f"| physical area={result.metrics.physical_area_units4 / 4:g} "
        f"| hash={result.to_report()['layout_hash'][:10]}",
        fontsize=9,
    )
    axis.set_xlabel("Physical X (token=4, channel=1 by default)")
    axis.set_ylabel("Physical Y")
    fig.tight_layout()

    png_path = output / f"{base_name}.png"
    svg_path = output / f"{base_name}.svg"
    report_path = output / f"{base_name}.layout.json"
    metadata = {"Creator": "Lilith SpellGraphLayoutLab", "Date": None}
    fig.savefig(png_path, bbox_inches="tight", metadata=metadata)
    fig.savefig(svg_path, bbox_inches="tight", metadata=metadata)
    plt.close(fig)
    report_path.write_text(
        json.dumps(result.to_report(), ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    return {"png": png_path, "svg": svg_path, "json": report_path}


class _GraphBuilder:
    def __init__(self) -> None:
        self.nodes: list[dict[str, Any]] = []
        self.edges: list[dict[str, Any]] = []
        self._counter = 0

    def add_node(
        self, kind: str, *, name: str | None = None, capacity: int | None = None
    ) -> str:
        self._counter += 1
        node_id = name or f"{kind}_{self._counter:02d}"
        node: dict[str, Any] = {"id": node_id, "kind": kind, "label": node_id}
        if capacity is not None:
            node["capacity"] = capacity
        self.nodes.append(node)
        return node_id

    def connect(self, parent: str, child: str, port: str, slot: int) -> None:
        self.edges.append({"parent": parent, "child": child, "port": port, "slot": slot})

    def document(self) -> dict[str, Any]:
        return {"version": 1, "nodes": self.nodes, "edges": self.edges}


def _add_root_with_cores(builder: _GraphBuilder, slot: int, core_count: int) -> list[str]:
    root = builder.add_node(KIND_ROOT, name=f"root_{ROOT_DIRECTIONS[slot]}", capacity=3)
    builder.connect(BOOK_ID, root, PORT_BOOK_ROOT, slot)
    cores: list[str] = []
    for core_slot in range(core_count):
        core = builder.add_node(KIND_CORE, name=f"core_{ROOT_DIRECTIONS[slot]}_{core_slot}")
        builder.connect(root, core, PORT_ROOT_CORES, core_slot)
        cores.append(core)
    return cores


def build_standard_cases() -> dict[str, dict[str, Any]]:
    """Return deterministic representative cases used by CLI and tests."""

    cases: dict[str, dict[str, Any]] = {}

    builder = _GraphBuilder()
    _add_root_with_cores(builder, 0, 1)
    cases["single_root_core"] = builder.document()

    builder = _GraphBuilder()
    for slot in range(4):
        _add_root_with_cores(builder, slot, 3)
    cases["four_roots_three_cores"] = builder.document()

    builder = _GraphBuilder()
    core = _add_root_with_cores(builder, 1, 1)[0]
    behavior = builder.add_node(KIND_BEHAVIOR, name="behavior")
    result = builder.add_node(KIND_RESULT, name="result")
    trigger = builder.add_node(KIND_TRIGGER, name="trigger", capacity=2)
    builder.connect(core, behavior, PORT_CORE_BEHAVIOR, 0)
    builder.connect(core, trigger, PORT_CORE_RESULTS, 0)
    builder.connect(core, result, PORT_CORE_RESULTS, 1)
    for slot in range(2):
        child_core = builder.add_node(KIND_CORE, name=f"trigger_core_{slot}")
        builder.connect(trigger, child_core, PORT_TRIGGER_CORES, slot)
    cases["core_all_ports"] = builder.document()

    builder = _GraphBuilder()
    core = _add_root_with_cores(builder, 0, 1)[0]
    trigger = builder.add_node(KIND_TRIGGER, name="fanout_trigger", capacity=4)
    builder.connect(core, trigger, PORT_CORE_RESULTS, 0)
    for slot in range(4):
        child_core = builder.add_node(KIND_CORE, name=f"fanout_core_{slot}")
        builder.connect(trigger, child_core, PORT_TRIGGER_CORES, slot)
    cases["trigger_fanout_four"] = builder.document()

    builder = _GraphBuilder()
    current_core = _add_root_with_cores(builder, 2, 1)[0]
    for depth in range(1, 5):
        trigger = builder.add_node(KIND_TRIGGER, name=f"depth_trigger_{depth}", capacity=1)
        builder.connect(current_core, trigger, PORT_CORE_RESULTS, 0)
        current_core = builder.add_node(KIND_CORE, name=f"depth_core_{depth}")
        builder.connect(trigger, current_core, PORT_TRIGGER_CORES, 0)
    result = builder.add_node(KIND_RESULT, name="depth_terminal_result")
    builder.connect(current_core, result, PORT_CORE_RESULTS, 1)
    cases["trigger_depth_four"] = builder.document()

    builder = _GraphBuilder()
    north_cores = _add_root_with_cores(builder, 0, 3)
    east_cores = _add_root_with_cores(builder, 1, 1)
    west_cores = _add_root_with_cores(builder, 3, 2)
    for index, core in enumerate(north_cores):
        result = builder.add_node(KIND_RESULT, name=f"north_result_{index}")
        builder.connect(core, result, PORT_CORE_RESULTS, index % 2)
    behavior = builder.add_node(KIND_BEHAVIOR, name="east_behavior")
    builder.connect(east_cores[0], behavior, PORT_CORE_BEHAVIOR, 0)
    trigger = builder.add_node(KIND_TRIGGER, name="west_trigger", capacity=3)
    builder.connect(west_cores[0], trigger, PORT_CORE_RESULTS, 1)
    for slot in range(3):
        child_core = builder.add_node(KIND_CORE, name=f"west_nested_core_{slot}")
        builder.connect(trigger, child_core, PORT_TRIGGER_CORES, slot)
        if slot != 1:
            result = builder.add_node(KIND_RESULT, name=f"west_nested_result_{slot}")
            builder.connect(child_core, result, PORT_CORE_RESULTS, slot // 2)
    cases["asymmetric_mixed"] = builder.document()

    builder = _GraphBuilder()
    compact_cores = _add_root_with_cores(builder, 1, 3)
    compact_behavior = builder.add_node(KIND_BEHAVIOR, name="compact_behavior")
    builder.connect(compact_cores[0], compact_behavior, PORT_CORE_BEHAVIOR, 0)
    compact_trigger = builder.add_node(KIND_TRIGGER, name="compact_trigger", capacity=2)
    builder.connect(compact_cores[0], compact_trigger, PORT_CORE_RESULTS, 0)
    for slot in range(2):
        nested = builder.add_node(KIND_CORE, name=f"compact_nested_core_{slot}")
        builder.connect(compact_trigger, nested, PORT_TRIGGER_CORES, slot)
    cases["compact_reference"] = builder.document()

    cases["max_nodes_64_balanced"] = build_balanced_max_node_case()
    cases["max_nodes_64"] = build_max_node_case()
    return cases


def build_balanced_max_node_case() -> dict[str, Any]:
    """Build four structurally identical 16-token arms (64 real tokens total)."""

    builder = _GraphBuilder()
    for direction_slot in range(4):
        direction = ROOT_DIRECTIONS[direction_slot]
        cores = _add_root_with_cores(builder, direction_slot, 3)
        for core_slot, core in enumerate(cores):
            behavior = builder.add_node(
                KIND_BEHAVIOR, name=f"behavior_{direction}_{core_slot}"
            )
            builder.connect(core, behavior, PORT_CORE_BEHAVIOR, 0)
            if core_slot == 0:
                trigger = builder.add_node(
                    KIND_TRIGGER, name=f"trigger_{direction}", capacity=3
                )
                builder.connect(core, trigger, PORT_CORE_RESULTS, 0)
                for nested_slot in range(3):
                    nested = builder.add_node(
                        KIND_CORE,
                        name=f"nested_core_{direction}_{nested_slot}",
                    )
                    builder.connect(trigger, nested, PORT_TRIGGER_CORES, nested_slot)
                result = builder.add_node(
                    KIND_RESULT, name=f"result_{direction}_{core_slot}_1"
                )
                builder.connect(core, result, PORT_CORE_RESULTS, 1)
                continue

            for result_slot in range(2):
                result = builder.add_node(
                    KIND_RESULT,
                    name=f"result_{direction}_{core_slot}_{result_slot}",
                )
                builder.connect(core, result, PORT_CORE_RESULTS, result_slot)

    document = builder.document()
    if len(document["nodes"]) != MAX_TOKEN_NODES:
        raise RuntimeError("Balanced fixture must contain exactly 64 real token nodes.")
    return document


def build_max_node_case() -> dict[str, Any]:
    builder = _GraphBuilder()
    core_queue: list[tuple[str, int]] = []
    for slot in range(4):
        for core in _add_root_with_cores(builder, slot, 3):
            core_queue.append((core, 0))

    index = 0
    while len(builder.nodes) < MAX_TOKEN_NODES and index < len(core_queue):
        core, trigger_depth = core_queue[index]
        index += 1
        if len(builder.nodes) < MAX_TOKEN_NODES:
            behavior = builder.add_node(KIND_BEHAVIOR)
            builder.connect(core, behavior, PORT_CORE_BEHAVIOR, 0)
        for result_slot in range(2):
            if len(builder.nodes) >= MAX_TOKEN_NODES:
                break
            if trigger_depth < MAX_TRIGGER_DEPTH:
                trigger = builder.add_node(KIND_TRIGGER, capacity=4)
                builder.connect(core, trigger, PORT_CORE_RESULTS, result_slot)
                for core_slot in range(4):
                    if len(builder.nodes) >= MAX_TOKEN_NODES:
                        break
                    child_core = builder.add_node(KIND_CORE)
                    builder.connect(trigger, child_core, PORT_TRIGGER_CORES, core_slot)
                    core_queue.append((child_core, trigger_depth + 1))
            else:
                result = builder.add_node(KIND_RESULT)
                builder.connect(core, result, PORT_CORE_RESULTS, result_slot)
    if len(builder.nodes) != MAX_TOKEN_NODES:
        raise RuntimeError(f"Failed to construct {MAX_TOKEN_NODES}-node fixture.")
    return builder.document()


def generate_random_graph(seed: int, max_nodes: int = MAX_TOKEN_NODES) -> dict[str, Any]:
    """Generate one deterministic valid graph with nested Trigger branches."""

    if not 1 <= max_nodes <= MAX_TOKEN_NODES:
        raise ValueError(f"max_nodes must be between 1 and {MAX_TOKEN_NODES}.")
    rng = random.Random(seed)
    builder = _GraphBuilder()

    def can_add(count: int = 1) -> bool:
        return len(builder.nodes) + count <= max_nodes

    def populate_core(core: str, trigger_depth: int) -> None:
        if can_add() and rng.random() < 0.55:
            behavior = builder.add_node(KIND_BEHAVIOR)
            builder.connect(core, behavior, PORT_CORE_BEHAVIOR, 0)
        for result_slot in range(2):
            if not can_add() or rng.random() >= 0.62:
                continue
            make_trigger = trigger_depth < MAX_TRIGGER_DEPTH and rng.random() < 0.48
            if not make_trigger:
                result = builder.add_node(KIND_RESULT)
                builder.connect(core, result, PORT_CORE_RESULTS, result_slot)
                continue
            capacity = rng.randint(0, 4)
            trigger = builder.add_node(KIND_TRIGGER, capacity=capacity)
            builder.connect(core, trigger, PORT_CORE_RESULTS, result_slot)
            child_count = rng.randint(0, capacity)
            child_cores: list[str] = []
            for core_slot in range(child_count):
                if not can_add():
                    break
                child_core = builder.add_node(KIND_CORE)
                builder.connect(trigger, child_core, PORT_TRIGGER_CORES, core_slot)
                child_cores.append(child_core)
            for child_core in child_cores:
                populate_core(child_core, trigger_depth + 1)

    root_count = rng.randint(1, min(4, max_nodes))
    for slot in rng.sample(range(4), root_count):
        if not can_add():
            break
        capacity = rng.randint(1, 3)
        root = builder.add_node(KIND_ROOT, name=f"root_{ROOT_DIRECTIONS[slot]}", capacity=capacity)
        builder.connect(BOOK_ID, root, PORT_BOOK_ROOT, slot)
        child_cores: list[str] = []
        for core_slot in range(rng.randint(0, capacity)):
            if not can_add():
                break
            core = builder.add_node(KIND_CORE)
            builder.connect(root, core, PORT_ROOT_CORES, core_slot)
            child_cores.append(core)
        for core in child_cores:
            populate_core(core, 0)
    return builder.document()


def run_suite(
    output_dir: str | Path,
    *,
    random_count: int = 256,
    seed: int = 20260816,
    geometry: LayoutGeometry | None = None,
) -> dict[str, Any]:
    """Render curated cases and validate a fixed-seed randomized corpus."""

    output = Path(output_dir)
    output.mkdir(parents=True, exist_ok=True)
    resolved_geometry = geometry or LayoutGeometry()
    case_reports: list[dict[str, Any]] = []
    failures: list[dict[str, Any]] = []

    for name, document in build_standard_cases().items():
        started = time.perf_counter()
        try:
            graph = LayoutGraph.from_dict(document)
            result = layout_graph(graph, resolved_geometry)
            paths = render_layout(graph, result, output, name)
            elapsed_ms = (time.perf_counter() - started) * 1000.0
            compactness: dict[str, Any] | None = None
            baseline = (
                LEGACY_COMPACTNESS_BASELINES_UNITS4.get(name)
                if resolved_geometry == LayoutGeometry()
                else None
            )
            if baseline is not None:
                ratio = result.metrics.real_token_area_units4 / baseline
                compactness = {
                    "legacy_area_units_x4": baseline,
                    "compact_area_units_x4": result.metrics.real_token_area_units4,
                    "ratio": round(ratio, 4),
                    "required_max_ratio": 0.75,
                    "passed": ratio <= 0.75,
                }
                if ratio > 0.75:
                    failures.append(
                        {
                            "name": name,
                            "issues": [
                                ValidationIssue(
                                    "COMPACTNESS_REGRESSION",
                                    f"Compactness ratio {ratio:.4f} exceeds 0.75.",
                                    name,
                                ).to_dict()
                            ],
                        }
                    )
            case_reports.append(
                {
                    "name": name,
                    "real_node_count": len(graph.nodes),
                    "virtual_slot_count": result.virtual_slot_count,
                    "elapsed_ms": round(elapsed_ms, 3),
                    "layout_hash": result.to_report()["layout_hash"],
                    "metrics": result.metrics.to_dict(),
                    "compactness": compactness,
                    "outputs": {key: str(path) for key, path in paths.items()},
                }
            )
        except (GraphValidationError, LayoutInvariantError) as exc:
            failures.append(
                {"name": name, "issues": [issue.to_dict() for issue in exc.issues]}
            )

    random_times: list[float] = []
    random_max_nodes = 0
    for offset in range(random_count):
        case_seed = seed + offset
        started = time.perf_counter()
        try:
            graph = LayoutGraph.from_dict(generate_random_graph(case_seed))
            result = layout_graph(graph, resolved_geometry)
            second_result = layout_graph(graph, resolved_geometry)
            if result.to_report()["layout_hash"] != second_result.to_report()["layout_hash"]:
                raise LayoutInvariantError(
                    [ValidationIssue("NON_DETERMINISTIC", "Repeated layout hashes differ.")]
                )
            random_times.append((time.perf_counter() - started) * 1000.0)
            random_max_nodes = max(random_max_nodes, len(graph.nodes))
        except (GraphValidationError, LayoutInvariantError) as exc:
            failures.append(
                {
                    "name": f"random_{case_seed}",
                    "issues": [issue.to_dict() for issue in exc.issues],
                }
            )

    sorted_times = sorted(random_times)
    percentile_index = max(0, math.ceil(len(sorted_times) * 0.95) - 1) if sorted_times else 0
    p95 = sorted_times[percentile_index] if sorted_times else 0.0
    summary = {
        "version": 2,
        "layout_model": "compact_channels",
        "geometry": resolved_geometry.to_dict(),
        "seed": seed,
        "curated_cases": case_reports,
        "random_cases": {
            "requested": random_count,
            "passed": len(random_times),
            "max_node_count": random_max_nodes,
            "mean_elapsed_ms": round(sum(random_times) / len(random_times), 3)
            if random_times
            else 0.0,
            "p95_elapsed_ms": round(p95, 3),
            "performance_warning": p95 > 250.0,
        },
        "failures": failures,
        "passed": not failures and len(random_times) == random_count,
    }
    (output / "suite_summary.json").write_text(
        json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    return summary


def _write_error_report(path: Path, error_type: str, issues: Sequence[ValidationIssue]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(
        json.dumps(
            {
                "version": 2,
                "error_type": error_type,
                "issues": [issue.to_dict() for issue in issues],
            },
            ensure_ascii=False,
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--input", type=Path, help="Version-1 spell graph JSON file.")
    mode.add_argument("--suite", action="store_true", help="Run curated and random cases.")
    parser.add_argument(
        "--output-dir", type=Path, default=Path("Temp/SpellGraphLayoutLab")
    )
    parser.add_argument("--name", help="Output base name for --input mode.")
    parser.add_argument("--seed", type=int, default=20260816)
    parser.add_argument("--random-count", type=int, default=256)
    parser.add_argument("--token-units", type=int, default=4)
    parser.add_argument("--channel-units", type=int, default=1)
    args = parser.parse_args(argv)

    try:
        geometry = LayoutGeometry(args.token_units, args.channel_units)
        if args.suite:
            summary = run_suite(
                args.output_dir,
                random_count=args.random_count,
                seed=args.seed,
                geometry=geometry,
            )
            print(json.dumps(summary, ensure_ascii=False, indent=2))
            return 0 if summary["passed"] else 3

        assert args.input is not None
        document = json.loads(args.input.read_text(encoding="utf-8"))
        graph = LayoutGraph.from_dict(document)
        result = layout_graph(graph, geometry)
        name = args.name or args.input.stem
        paths = render_layout(graph, result, args.output_dir, name)
        print(
            json.dumps(
                {
                    "layout_hash": result.to_report()["layout_hash"],
                    "metrics": result.metrics.to_dict(),
                    "outputs": {key: str(path) for key, path in paths.items()},
                },
                ensure_ascii=False,
                indent=2,
            )
        )
        return 0
    except GraphValidationError as exc:
        name = args.name or (args.input.stem if args.input else "suite")
        _write_error_report(
            args.output_dir / f"{name}.error.json", "graph_validation", exc.issues
        )
        print(str(exc), file=sys.stderr)
        return 2
    except LayoutInvariantError as exc:
        name = args.name or (args.input.stem if args.input else "suite")
        _write_error_report(
            args.output_dir / f"{name}.error.json", "layout_invariant", exc.issues
        )
        print(str(exc), file=sys.stderr)
        return 3
    except (OSError, ValueError, json.JSONDecodeError) as exc:
        print(f"Input error: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
