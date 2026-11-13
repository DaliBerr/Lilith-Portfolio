from __future__ import annotations

import copy
import json
import random
from pathlib import Path

import pytest

from Tools.SpellGraphLayoutLab.spell_graph_layout import (
    BOOK_ID,
    KIND_BEHAVIOR,
    KIND_CORE,
    KIND_RESULT,
    KIND_ROOT,
    KIND_TRIGGER,
    MAX_TOKEN_NODES,
    PORT_BOOK_ROOT,
    PORT_CORE_BEHAVIOR,
    PORT_CORE_RESULTS,
    PORT_ROOT_CORES,
    PORT_TRIGGER_CORES,
    EdgeRoute,
    GraphValidationError,
    LayoutGraph,
    LayoutGeometry,
    LEGACY_COMPACTNESS_BASELINES_UNITS4,
    build_balanced_max_node_case,
    build_max_node_case,
    build_standard_cases,
    generate_random_graph,
    inspect_layout,
    layout_graph,
    render_layout,
    validate_graph,
)


def _codes(document: dict) -> set[str]:
    return {issue.code for issue in validate_graph(document)}


def _one_core_with_all_ports(slot: int) -> dict:
    return {
        "version": 1,
        "nodes": [
            {"id": "root", "kind": KIND_ROOT, "capacity": 3},
            {"id": "core", "kind": KIND_CORE},
            {"id": "behavior", "kind": KIND_BEHAVIOR},
            {"id": "result_left", "kind": KIND_RESULT},
            {"id": "result_right", "kind": KIND_RESULT},
        ],
        "edges": [
            {"parent": BOOK_ID, "child": "root", "port": PORT_BOOK_ROOT, "slot": slot},
            {"parent": "root", "child": "core", "port": PORT_ROOT_CORES, "slot": 0},
            {
                "parent": "core",
                "child": "behavior",
                "port": PORT_CORE_BEHAVIOR,
                "slot": 0,
            },
            {
                "parent": "core",
                "child": "result_left",
                "port": PORT_CORE_RESULTS,
                "slot": 0,
            },
            {
                "parent": "core",
                "child": "result_right",
                "port": PORT_CORE_RESULTS,
                "slot": 1,
            },
        ],
    }


def _dot(vector: tuple[int, int], direction: tuple[int, int]) -> int:
    return vector[0] * direction[0] + vector[1] * direction[1]


def _subtract(first: tuple[int, int], second: tuple[int, int]) -> tuple[int, int]:
    return (first[0] - second[0], first[1] - second[1])


def test_standard_cases_validate_and_satisfy_all_layout_invariants() -> None:
    for name, document in build_standard_cases().items():
        graph = LayoutGraph.from_dict(document)
        assert validate_graph(graph) == [], name
        result = layout_graph(graph)
        assert inspect_layout(graph, result.positions, result.routes) == [], name
        assert result.real_node_count == len(graph.nodes), name
        assert set(node.id for node in graph.nodes) <= set(result.positions), name
        assert len(result.positions) == len(result.display_nodes), name
        assert len(result.routes) == len(result.display_nodes), name


def test_max_case_contains_exactly_sixty_four_token_nodes() -> None:
    graph = LayoutGraph.from_dict(build_max_node_case())
    assert len(graph.nodes) == MAX_TOKEN_NODES
    assert validate_graph(graph) == []
    result = layout_graph(graph)
    assert result.real_node_count == MAX_TOKEN_NODES
    assert len(result.positions) > MAX_TOKEN_NODES
    assert result.metrics.line_cell_count > 0


@pytest.mark.parametrize(
    ("slot", "outward"),
    [
        (0, (0, 1)),
        (1, (1, 0)),
        (2, (0, -1)),
        (3, (-1, 0)),
    ],
)
def test_core_semantic_ports_rotate_with_root_direction(
    slot: int, outward: tuple[int, int]
) -> None:
    graph = LayoutGraph.from_dict(_one_core_with_all_ports(slot))
    result = layout_graph(graph)
    positions = result.positions
    left = (-outward[1], outward[0])

    root_to_core = _subtract(positions["core"], positions["root"])
    behavior_delta = _subtract(positions["behavior"], positions["core"])
    result_left_delta = _subtract(positions["result_left"], positions["core"])
    result_right_delta = _subtract(positions["result_right"], positions["core"])

    assert _dot(root_to_core, outward) > 0
    assert _dot(behavior_delta, outward) > 0
    assert _dot(behavior_delta, left) == 0
    assert _dot(result_left_delta, left) > 0
    assert _dot(result_right_delta, left) < 0


def test_trigger_four_way_fanout_uses_one_shared_outgoing_net() -> None:
    graph = LayoutGraph.from_dict(build_standard_cases()["trigger_fanout_four"])
    result = layout_graph(graph)
    routes = [
        route
        for route in result.routes.values()
        if route.edge.parent == "fanout_trigger"
    ]
    assert len(routes) == 4
    assert len({route.net_id for route in routes}) == 1
    shared_cells = set(routes[0].track_points)
    for route in routes[1:]:
        shared_cells &= set(route.track_points)
    assert shared_cells

    trigger = result.positions["fanout_trigger"]
    child_projections = []
    outward = (0, 1)
    left = (-outward[1], outward[0])
    for slot in range(4):
        child = result.positions[f"fanout_core_{slot}"]
        child_projections.append(_dot(_subtract(child, trigger), left))
    assert child_projections == sorted(child_projections, reverse=True)


def test_layout_is_independent_of_input_array_order() -> None:
    original = build_standard_cases()["asymmetric_mixed"]
    shuffled = copy.deepcopy(original)
    rng = random.Random(813)
    rng.shuffle(shuffled["nodes"])
    rng.shuffle(shuffled["edges"])

    first = layout_graph(original).to_report()
    second = layout_graph(shuffled).to_report()
    assert first["layout_hash"] == second["layout_hash"]
    assert first == second


def test_random_corpus_of_256_graphs_is_valid_and_deterministic() -> None:
    for offset in range(256):
        document = generate_random_graph(20260816 + offset)
        graph = LayoutGraph.from_dict(document)
        assert validate_graph(graph) == [], offset
        first = layout_graph(graph)
        second = layout_graph(graph)
        assert first.to_report()["layout_hash"] == second.to_report()["layout_hash"], offset
        assert inspect_layout(graph, first.positions, first.routes) == [], offset


def test_renderer_writes_png_svg_and_canonical_json(tmp_path: Path) -> None:
    graph = LayoutGraph.from_dict(build_standard_cases()["core_all_ports"])
    result = layout_graph(graph)
    outputs = render_layout(graph, result, tmp_path, "render_smoke")

    assert outputs["png"].stat().st_size > 1000
    assert outputs["svg"].stat().st_size > 1000
    report = json.loads(outputs["json"].read_text(encoding="utf-8"))
    assert report["layout_hash"] == result.to_report()["layout_hash"]
    assert report["violations"] == []
    assert report["version"] == 2
    assert report["layout_model"] == "compact_channels"
    assert report["geometry"] == {
        "token_units": 4,
        "channel_units": 1,
        "pitch_units": 5,
    }
    assert all("cells" not in route for route in report["routes"])


def test_virtual_slots_are_stable_and_participate_in_layout() -> None:
    graph = LayoutGraph.from_dict(build_standard_cases()["single_root_core"])
    first = layout_graph(graph)
    second = layout_graph(graph)

    assert first.real_node_count == 2
    assert first.virtual_slot_count == 8
    assert "@slot:book:book_root:1" in first.display_nodes
    assert "@slot:root_north:root_cores:1" in first.display_nodes
    assert "@slot:core_north_0:core_behavior:0" in first.display_nodes
    assert first.positions == second.positions
    assert first.to_report()["layout_hash"] == second.to_report()["layout_hash"]


def test_nodes_use_even_placement_centers_and_lines_use_narrow_channels() -> None:
    result = layout_graph(build_standard_cases()["asymmetric_mixed"])
    assert all(x % 2 == 0 and y % 2 == 0 for x, y in result.positions.values())
    assert all(
        x % 2 != 0 or y % 2 != 0
        for route in result.routes.values()
        for x, y in route.track_points
    )


def test_inspector_rejects_unrelated_net_channel_crossing() -> None:
    graph = LayoutGraph.from_dict(build_standard_cases()["core_all_ports"])
    result = layout_graph(graph)
    candidates = [
        route
        for route in result.routes.values()
        if not route.edge.is_virtual and route.edge.parent != BOOK_ID
    ]
    first = candidates[0]
    second = next(route for route in candidates[1:] if route.net_id != first.net_id)
    corrupted = dict(result.routes)
    corrupted[second.edge.id] = EdgeRoute(
        second.edge,
        second.net_id,
        first.track_points,
    )

    codes = {issue.code for issue in inspect_layout(graph, result.positions, corrupted)}
    assert "NET_OVERLAP" in codes


def test_default_geometry_is_four_to_one_and_custom_geometry_is_hashed() -> None:
    document = build_standard_cases()["compact_reference"]
    default = layout_graph(document)
    doubled = layout_graph(document, LayoutGeometry(8, 2))

    assert default.geometry == LayoutGeometry(4, 1)
    assert default.positions == doubled.positions
    assert doubled.metrics.physical_area_units4 == default.metrics.physical_area_units4 * 4
    assert default.to_report()["layout_hash"] != doubled.to_report()["layout_hash"]


def test_branch_heavy_cases_beat_frozen_full_cell_baselines() -> None:
    cases = build_standard_cases()
    for name, baseline in LEGACY_COMPACTNESS_BASELINES_UNITS4.items():
        result = layout_graph(cases[name])
        assert result.metrics.real_token_area_units4 <= baseline * 0.75, name


def test_balanced_max_case_contains_64_real_tokens_across_four_arms() -> None:
    graph = LayoutGraph.from_dict(build_balanced_max_node_case())
    assert len(graph.nodes) == MAX_TOKEN_NODES
    assert validate_graph(graph) == []
    result = layout_graph(graph)
    assert result.real_node_count == MAX_TOKEN_NODES
    assert result.virtual_slot_count == 36
    assert result.metrics.opposite_extent_imbalance == 0


def test_fifth_root_is_rejected() -> None:
    document = build_standard_cases()["four_roots_three_cores"]
    document = copy.deepcopy(document)
    document["nodes"].append({"id": "root_fifth", "kind": KIND_ROOT, "capacity": 3})
    document["edges"].append(
        {"parent": BOOK_ID, "child": "root_fifth", "port": PORT_BOOK_ROOT, "slot": 4}
    )
    assert {"ROOT_LIMIT", "BOOK_EDGE"} <= _codes(document)


def test_fourth_root_core_is_rejected() -> None:
    document = build_standard_cases()["single_root_core"]
    document = copy.deepcopy(document)
    document["nodes"].append({"id": "core_fourth", "kind": KIND_CORE})
    document["edges"].append(
        {
            "parent": "root_north",
            "child": "core_fourth",
            "port": PORT_ROOT_CORES,
            "slot": 3,
        }
    )
    assert "INCOMPATIBLE_EDGE" in _codes(document)


def test_second_behavior_and_third_result_are_rejected() -> None:
    document = _one_core_with_all_ports(0)
    document["nodes"].extend(
        [
            {"id": "behavior_two", "kind": KIND_BEHAVIOR},
            {"id": "result_three", "kind": KIND_RESULT},
        ]
    )
    document["edges"].extend(
        [
            {
                "parent": "core",
                "child": "behavior_two",
                "port": PORT_CORE_BEHAVIOR,
                "slot": 1,
            },
            {
                "parent": "core",
                "child": "result_three",
                "port": PORT_CORE_RESULTS,
                "slot": 2,
            },
        ]
    )
    codes = _codes(document)
    assert {"BEHAVIOR_LIMIT", "RESULT_LIMIT", "INCOMPATIBLE_EDGE"} <= codes


def test_trigger_capacity_is_enforced() -> None:
    document = build_standard_cases()["trigger_fanout_four"]
    document = copy.deepcopy(document)
    for node in document["nodes"]:
        if node["id"] == "fanout_trigger":
            node["capacity"] = 3
    codes = _codes(document)
    assert {"INCOMPATIBLE_EDGE", "TRIGGER_OVER_CAPACITY"} <= codes


def test_trigger_depth_five_is_rejected() -> None:
    document = build_standard_cases()["trigger_depth_four"]
    document = copy.deepcopy(document)
    terminal_core = "depth_core_4"
    document["nodes"].extend(
        [
            {"id": "depth_trigger_5", "kind": KIND_TRIGGER, "capacity": 1},
            {"id": "depth_core_5", "kind": KIND_CORE},
        ]
    )
    # Move the existing slot-1 terminal Result to slot 0, leaving slot 1 for the fifth Trigger.
    for edge in document["edges"]:
        if edge["parent"] == terminal_core and edge["child"] == "depth_terminal_result":
            edge["slot"] = 0
    document["edges"].extend(
        [
            {
                "parent": terminal_core,
                "child": "depth_trigger_5",
                "port": PORT_CORE_RESULTS,
                "slot": 1,
            },
            {
                "parent": "depth_trigger_5",
                "child": "depth_core_5",
                "port": PORT_TRIGGER_CORES,
                "slot": 0,
            },
        ]
    )
    assert "TRIGGER_DEPTH" in _codes(document)


def test_cycle_and_multiple_parent_are_rejected() -> None:
    document = {
        "version": 1,
        "nodes": [
            {"id": "root", "kind": KIND_ROOT, "capacity": 1},
            {"id": "core_a", "kind": KIND_CORE},
            {"id": "trigger", "kind": KIND_TRIGGER, "capacity": 1},
            {"id": "core_b", "kind": KIND_CORE},
        ],
        "edges": [
            {"parent": BOOK_ID, "child": "root", "port": PORT_BOOK_ROOT, "slot": 0},
            {"parent": "root", "child": "core_a", "port": PORT_ROOT_CORES, "slot": 0},
            {"parent": "core_a", "child": "trigger", "port": PORT_CORE_RESULTS, "slot": 0},
            {"parent": "trigger", "child": "core_b", "port": PORT_TRIGGER_CORES, "slot": 0},
            {"parent": "core_b", "child": "trigger", "port": PORT_CORE_RESULTS, "slot": 0},
        ],
    }
    codes = _codes(document)
    assert {"CYCLE", "MULTIPLE_PARENTS"} <= codes


def test_sixty_fifth_node_is_rejected() -> None:
    document = build_max_node_case()
    document = copy.deepcopy(document)
    document["nodes"].append({"id": "node_65", "kind": KIND_RESULT})
    assert {"NODE_LIMIT", "ORPHAN"} <= _codes(document)


def test_layout_graph_raises_instead_of_partially_laying_out_invalid_graph() -> None:
    document = build_standard_cases()["single_root_core"]
    document = copy.deepcopy(document)
    document["edges"][1]["slot"] = 7
    with pytest.raises(GraphValidationError):
        layout_graph(document)
