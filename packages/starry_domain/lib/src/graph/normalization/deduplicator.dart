/// 节点去重器 —— 对应任务书 §7.2 Step 2/4 与 §14.1 语义测试。
///
/// 规则：
/// - 同一概念（规范键相同且语境相同、约定相同）→ 复用已有节点，合并别名；
/// - 不等价同名定义（不同 context / conventionTag）→ 允许共存为不同 ID；
/// - 绝不因为展示名相同就合并语境不同的节点。

library;

import '../graph.dart';

import '../node.dart';

import 'name_normalizer.dart';

class DedupResult {
  const DedupResult._(this.node, this.mergedAliases);
  final GraphNode node;

  /// 是否向既有节点合并了新别名（即未新建副本）。
  final bool mergedAliases;
}

class NodeDeduplicator {
  const NodeDeduplicator(this.graph);

  final KnowledgeGraph graph;

  /// 查找与候选节点「等价身份」的既有节点。
  ///
  /// 身份判定 = 规范键相同 + 类型相同 + context 相同 + conventionTag 相同。
  /// 仅靠名字相同而语境不同 ⇒ 返回 null（调用方应新建节点）。
  GraphNode? findEquivalent(GraphNode candidate) {
    final key = NameNormalizer.normalize(candidate.canonicalName);
    for (final node in graph.nodes.values) {
      if (node.type != candidate.type) continue;
      if (node.context != candidate.context) continue;
      if (node.conventionTag != candidate.conventionTag) continue;
      if (NameNormalizer.normalize(node.canonicalName) == key) {
        return node;
      }
      // 别名命中同样算等价身份
      for (final alias in node.aliases) {
        if (NameNormalizer.normalize(alias) == key) return node;
      }
    }
    return null;
  }

  /// 写入候选：存在等价节点则合并别名并返回既有节点，否则插入新节点。
  DedupResult mergeOrInsert(GraphNode candidate) {
    final existing = findEquivalent(candidate);
    if (existing == null) {
      graph.upsertNode(candidate);
      return DedupResult._(candidate, false);
    }
    final merged = existing.mergeAliases([
      candidate.canonicalName,
      if (candidate.displayName != null) candidate.displayName!,
      ...candidate.aliases,
    ]);
    graph.upsertNode(merged);
    return DedupResult._(merged, true);
  }
}
