import 'dart:math' as math;

import 'package:starry_domain/starry_domain.dart';

/// Deterministic synthetic graphs for measuring the graph layer on real
/// hardware.
///
/// The shapes mirror what a grown group-theory graph looks like — a few hubs,
/// a long dependency spine, and cross links — instead of a uniform grid, so the
/// numbers are not flattered by an unrealistically regular layout. The same
/// seed always produces the same graph, which is what makes repeated runs
/// comparable.
abstract final class GraphBench {
  static const _topics = [
    '群', '子群', '陪集', '正规子群', '商群', '群同态', '核', '像', '同构',
    '循环群', '交换群', '置换群', '对称群', '交错群', '生成元', '自由群',
    '直积', '半直积', '作用', '轨道', '稳定子', '西罗子群', '可解群', '单群',
    '特征子群', '中心', '正规化子', '换位子群', '指数', '阶',
  ];

  static const _kinds = ['定义', '定理', '引理', '推论', '命题', '性质'];

  /// A graph with exactly [nodeCount] nodes. Edge count is deterministic per
  /// size so two runs with the same size are byte-identical after sorting.
  static KnowledgeGraph build(int nodeCount, {int seed = 20261029}) {
    if (nodeCount < 2) {
      throw ArgumentError.value(nodeCount, 'nodeCount', 'must be >= 2');
    }
    final now = DateTime.utc(2026, 10, 29);
    final graph = KnowledgeGraph();
    final random = math.Random(seed);
    final ids = <String>[];
    final types = <String, NodeType>{};

    for (var i = 0; i < nodeCount; i++) {
      final id = 'bn${i.toString().padLeft(4, '0')}';
      ids.add(id);
      // Roughly one in five is a proposition, like the seed graph.
      final isProposition = i % 5 == 4;
      final type = isProposition ? NodeType.proposition : NodeType.definition;
      types[id] = type;
      final topic = _topics[i % _topics.length];
      final kind = _kinds[(i ~/ _topics.length) % _kinds.length];
      final name = isProposition
          ? '$topic$kind ${i.toString().padLeft(3, '0')}'
          : '$topic ${i.toString().padLeft(3, '0')}';
      graph.upsertNode(
        GraphNode(
          id: id,
          type: type,
          canonicalName: name,
          aliases: ['Bench $i', 'bench_${i}_alias'],
          summary: isProposition
              ? '$topic 的第 ${i % 17 + 1} 条性质：在给定条件下成立。'
              : '$topic 的第 ${i % 17 + 1} 种刻画。',
          formalContent: isProposition
              ? r'若 $G$ 满足条件，则结论成立。'
              : r'$G$ 是满足某组公理的结构。',
          assumptions: isProposition ? ['条件 A 成立'] : const [],
          conclusions: isProposition ? ['结论 B 成立'] : const [],
          domainTags: const ['group_theory', 'benchmark'],
          reviewStatus: ReviewStatus.seed,
          createdAt: now,
          updatedAt: now,
        ),
      );
    }

    // Dependency spine: each node may depend on up to 3 earlier nodes, biased
    // toward a few hubs so the graph has realistic in/out degree spread.
    var edgeSerial = 0;
    for (var i = 1; i < nodeCount; i++) {
      final id = ids[i];
      if (types[id] == NodeType.proposition) {
        // V1 forbids proposition → definition dependencies; a proposition can
        // still depend on other propositions and definitions pointing *at* it.
      }
      final fanout = i < 10 ? i : 1 + random.nextInt(3);
      for (var k = 0; k < fanout; k++) {
        // Hub bias: 60% of edges come from the first max(8, n/10) nodes.
        final hubWindow = math.max(8, nodeCount ~/ 10);
        final sourceIndex = random.nextDouble() < 0.6
            ? random.nextInt(math.min(hubWindow, i))
            : random.nextInt(i);
        if (sourceIndex == i) continue;
        final sourceId = ids[sourceIndex];
        // A proposition must not be the *source* of a dependency into a
        // definition (task spec §5.3).
        if (types[sourceId] == NodeType.proposition &&
            types[id] == NodeType.definition) {
          continue;
        }
        edgeSerial++;
        try {
          graph.upsertEdge(
            GraphEdge(
              id: 'be${edgeSerial.toString().padLeft(5, '0')}',
              sourceNodeId: sourceId,
              targetNodeId: id,
              type: EdgeType.dependency,
              explanation: '$sourceId 是 $id 的前置。',
              reviewStatus: ReviewStatus.seed,
              createdAt: now,
            ),
          );
        } on StateError {
          // Duplicate relation — the generator is allowed to collide.
        }
      }
    }
    // A handful of undirected related edges, like the seed's coset↔Lagrange.
    for (var i = 0; i + 7 < nodeCount; i += 11) {
      edgeSerial++;
      try {
        graph.upsertEdge(
          GraphEdge(
            id: 'be${edgeSerial.toString().padLeft(5, '0')}',
            sourceNodeId: ids[i],
            targetNodeId: ids[i + 7],
            type: EdgeType.related,
            explanation: '${ids[i]} 与 ${ids[i + 7]} 通常一起出现。',
            reviewStatus: ReviewStatus.seed,
            createdAt: now,
          ),
        );
      } on StateError {
        // Duplicate relation.
      }
    }
    return graph;
  }

  /// The three measured sizes.
  static const sizes = [200, 500, 1000];
}
