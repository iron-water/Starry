/// 图遍历 —— 依赖方向的确定性遍历，支持环、限深与收集策略。
///
/// 方向约定（任务书 §5.5）：dependency 永远是 基础 → 后续，
/// 遍历时绝不因焦点改变而反转原边。

library;

import 'edge.dart';

import 'graph.dart';

import 'node.dart';

/// 从焦点出发的可达子图（限定深度）。
class ReachableSubgraph {
  const ReachableSubgraph({required this.nodes, required this.edges});
  final Set<GraphNode> nodes;
  final Set<GraphEdge> edges;
}

class GraphTraversal {
  const GraphTraversal(this.graph);

  final KnowledgeGraph graph;

  /// 沿 dependency 正向（后续方向）BFS，收集 [startId] 的下游知识。
  ReachableSubgraph downstream(
    String startId, {
    int maxDepth = 2,
    bool includeRelated = true,
  }) =>
      _bfs(startId, maxDepth: maxDepth, forward: true,
          includeRelated: includeRelated);

  /// 沿 dependency 反向（前置方向）BFS，收集 [startId] 的上游基础。
  /// 注意：这是「读取方向」反转，而非边方向反转——数据层方向不变。
  ReachableSubgraph upstream(
    String startId, {
    int maxDepth = 2,
    bool includeRelated = true,
  }) =>
      _bfs(startId, maxDepth: maxDepth, forward: false,
          includeRelated: includeRelated);

  /// 检查是否存在 dependency 有向环（允许数学上合理的环，仅用于报告）。
  List<List<String>> findDependencyCycles() {
    final cycles = <List<String>>[];
    final state = <String, int>{}; // 0=unvisited 1=inStack 2=done
    final stack = <String>[];

    void dfs(String id) {
      state[id] = 1;
      stack.add(id);
      for (final eid in _depOutIds(id)) {
        final edge = graph.edges[eid]!;
        final next = edge.targetNodeId;
        final s = state[next] ?? 0;
        if (s == 1) {
          final idx = stack.indexOf(next);
          cycles.add(stack.sublist(idx).toList());
        } else if (s == 0) {
          dfs(next);
        }
      }
      stack.removeLast();
      state[id] = 2;
    }

    for (final id in graph.nodes.keys) {
      if ((state[id] ?? 0) == 0) dfs(id);
    }
    return cycles;
  }

  /// 传递性前置闭包：从 [nodeId] 沿 dependency 反向到达的全部节点 ID。
  Set<String> transitivePrerequisites(String nodeId) =>
      _closure(nodeId, forward: false);

  /// 传递性后续闭包。
  Set<String> transitiveSuccessors(String nodeId) =>
      _closure(nodeId, forward: true);

  // ── internal ─────────────────────────────────────────

  Set<String> _depOutIds(String id) =>
      graph.edgesIncidentTo(id)
          .where((e) => e.type == EdgeType.dependency && e.sourceNodeId == id)
          .map((e) => e.id)
          .toSet();

  Set<String> _closure(String startId, {required bool forward}) {
    final seen = <String>{startId};
    final queue = <String>[startId];
    var cursor = 0;
    while (cursor < queue.length) {
      final cur = queue[cursor++];
      final nextIds = forward
          ? graph.successorsOf(cur).map((n) => n.id)
          : graph.prerequisitesOf(cur).map((n) => n.id);
      for (final nid in nextIds) {
        if (seen.add(nid)) queue.add(nid);
      }
    }
    return seen;
  }

  ReachableSubgraph _bfs(
    String startId, {
    required int maxDepth,
    required bool forward,
    required bool includeRelated,
  }) {
    final visited = <GraphNode>{};
    final collectedEdges = <GraphEdge>{};
    final start = graph.nodeById(startId);
    if (start == null) {
      return ReachableSubgraph(nodes: visited, edges: collectedEdges);
    }
    // (nodeId, depth)
    final queue = <(String, int)>[(startId, 0)];
    final seen = <String>{startId};

    var cursor = 0;
    while (cursor < queue.length) {
      final (curId, depth) = queue[cursor++];
      final node = graph.nodeById(curId);
      if (node == null) continue;
      visited.add(node);
      if (depth >= maxDepth) continue;

      for (final edge in graph.edgesIncidentTo(curId)) {
        String? nextId;
        if (edge.type == EdgeType.dependency) {
          if (forward && edge.sourceNodeId == curId) {
            nextId = edge.targetNodeId;
          } else if (!forward && edge.targetNodeId == curId) {
            nextId = edge.sourceNodeId;
          }
        } else if (includeRelated) {
          nextId =
              edge.sourceNodeId == curId ? edge.targetNodeId : edge.sourceNodeId;
        }
        if (nextId == null) continue;
        collectedEdges.add(edge);
        if (seen.add(nextId)) queue.add((nextId, depth + 1));
      }
    }
    return ReachableSubgraph(nodes: visited, edges: collectedEdges);
  }
}
