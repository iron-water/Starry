/// 候选合并器 —— 对应任务书 §7.2 Step 6/7。
///
/// 输入 AI/外部产出的结构化节点与边候选，经过验证+去重后合并进全局图。
/// 保证：重复扩图请求不会无限复制相同知识（幂等合并）。

library;

import '../graph/edge.dart';

import '../graph/graph.dart';

import '../graph/node.dart';

import '../graph/normalization/deduplicator.dart';

import '../graph/validation/graph_validator.dart';

/// 一次合并的完整结果报告。
class MergeResult {
  const MergeResult({
    required this.addedNodes,
    required this.reusedNodes,
    required this.addedEdges,
    required this.skippedEdges,
    required this.issues,
  });

  final List<GraphNode> addedNodes;
  final List<GraphNode> reusedNodes;
  final List<GraphEdge> addedEdges;

  /// 因已存在等价关系而跳过的候选边（幂等行为）。
  final List<GraphEdge> skippedEdges;
  final List<GraphIssue> issues;

  bool get hasErrors =>
      issues.any((i) => i.severity == IssueSeverity.error);
}

/// 候选边：可能以「名称」引用节点（AI 输出常见形式）。
class CandidateEdge {
  const CandidateEdge({
    required this.id,
    required this.sourceRef,
    required this.targetRef,
    required this.type,
    this.explanation = '',
    this.confidence = 1.0,
    this.reviewStatus = ReviewStatus.aiGenerated,
  });

  /// 端点引用：可以是节点 ID，也可以是名称/别名（由合并器解析）。
  final String sourceRef;
  final String targetRef;
  final String id;
  final EdgeType type;
  final String explanation;
  final double confidence;
  final ReviewStatus reviewStatus;
}

class GraphMerger {
  GraphMerger(this.graph, {GraphValidator? validator})
      : _validator = validator ?? const GraphValidator();

  final KnowledgeGraph graph;
  final GraphValidator _validator;

  /// 幂等合并：已存在节点复用，已存在关系跳过。
  MergeResult merge({
    List<GraphNode> candidateNodes = const [],
    List<CandidateEdge> candidateEdges = const [],
    DateTime? now,
  }) {
    // Work on a snapshot first. A rejected batch must leave the live graph
    // byte-for-byte equivalent, including its adjacency indexes.
    final working = KnowledgeGraph.fromJson(graph.toJson());
    final issues = <GraphIssue>[];
    final added = <GraphNode>[];
    final reused = <GraphNode>[];
    final dedup = NodeDeduplicator(working);

    // 本地引用解析表：候选节点自身的 id/name/alias → 合并后真实节点 ID。
    final refMap = <String, String>{};

    // Step 1: 节点去重合并
    final seenNodeIds = <String>{};
    for (final candidate in candidateNodes) {
      if (!seenNodeIds.add(candidate.id)) {
        issues.add(GraphIssue(IssueSeverity.error, 'dup-node-id',
            '候选节点 ID 重复: ${candidate.id}'));
        continue;
      }
      final nodeIssues = _validator.validateNode(candidate);
      final errs = nodeIssues
          .where((i) => i.severity == IssueSeverity.error)
          .toList();
      if (errs.isNotEmpty) {
        issues.addAll(errs);
        continue;
      }
      issues.addAll(nodeIssues);
      try {
        final result = dedup.mergeOrInsert(candidate);
        (result.mergedAliases ? reused : added).add(result.node);
        // 登记所有可能引用形式 → 真实节点 ID
        refMap[candidate.id] = result.node.id;
        refMap[candidate.canonicalName] = result.node.id;
        if (candidate.displayName != null) {
          refMap[candidate.displayName!] = result.node.id;
        }
        for (final a in candidate.aliases) {
          refMap[a] = result.node.id;
        }
      } on Object catch (error) {
        issues.add(GraphIssue(IssueSeverity.error, 'node-write-failed',
            '候选节点 ${candidate.id} 写入失败: $error'));
      }
      continue;
    }
    // Step 2: 边合并（解析引用 → 校验 → 去重 → 写入）
    final addedEdges = <GraphEdge>[];
    final skippedEdges = <GraphEdge>[];
    final seenIds = <String>{};

    for (final ce in candidateEdges) {
      if (!seenIds.add(ce.id)) {
        issues.add(GraphIssue(IssueSeverity.error, 'dup-edge-id',
            '候选边 ID 重复: ${ce.id}'));
        continue;
      }
      final srcId = _resolveRef(working, ce.sourceRef, refMap);
      final dstId = _resolveRef(working, ce.targetRef, refMap);
      if (srcId == null || dstId == null) {
        issues.add(GraphIssue(IssueSeverity.error, 'edge-unresolved',
            '边 ${ce.id} 端点无法解析: ${ce.sourceRef} → ${ce.targetRef}'));
        continue;
      }
      final edge = GraphEdge(
        id: ce.id,
        sourceNodeId: srcId,
        targetNodeId: dstId,
        type: ce.type,
        explanation: ce.explanation,
        confidence: ce.confidence,
        reviewStatus: ce.reviewStatus,
        createdAt: now ?? DateTime.now(),
      );
      final problems = _validator.checkNewRelation(working, edge);
      if (problems.any((i) => i.code == 'relation-exists')) {
        // 幂等：已存在等价关系不算错误，记入 skipped。
        skippedEdges.add(edge);
        issues.addAll(problems.where((i) => i.code != 'relation-exists'));
        continue;
      }
      if (problems.any((i) => i.severity == IssueSeverity.error)) {
        issues.addAll(problems);
        continue;
      }
      issues.addAll(problems);
      working.upsertEdge(edge, allowReplace: false);
      addedEdges.add(edge);
    }

    if (issues.any((issue) => issue.severity == IssueSeverity.error)) {
      return MergeResult(
        addedNodes: const [],
        reusedNodes: const [],
        addedEdges: const [],
        skippedEdges: const [],
        issues: issues,
      );
    }
    graph.replaceWith(working);
    return MergeResult(
      addedNodes: added,
      reusedNodes: reused,
      addedEdges: addedEdges,
      skippedEdges: skippedEdges,
      issues: issues,
    );
  }

  String? _resolveRef(
      KnowledgeGraph source, String ref, Map<String, String> refMap) {
    if (refMap.containsKey(ref)) return refMap[ref];
    final existing = source.resolve(ref);
    return existing?.id;
  }
}
