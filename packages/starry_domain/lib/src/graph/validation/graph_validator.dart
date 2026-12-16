/// 图验证器 —— 对应任务书 §7.2 Step 4/5/6 与 §14.1 语义测试。
///
/// 校验内容：
/// - 节点：类型合法、命题必须含完整条件与结论、字段完整性；
/// - 边：端点存在、不自环、方向语义合法、related 不重复反向存储、
///       dependency 不重复、跨类型规则（禁止 proposition→definition 有向边）。

library;

import '../edge.dart';

import '../graph.dart';

import '../node.dart';

import '../normalization/name_normalizer.dart';

class GraphIssue {
  const GraphIssue(this.severity, this.code, this.message);
  final IssueSeverity severity;
  final String code;
  final String message;
  @override
  String toString() => '[${severity.name}] $code: $message';
}

enum IssueSeverity { error, warning }

class GraphValidationReport {
  const GraphValidationReport(this.issues);
  final List<GraphIssue> issues;

  bool get isValid => !issues.any((i) => i.severity == IssueSeverity.error);
  List<GraphIssue> get errors =>
      issues.where((i) => i.severity == IssueSeverity.error).toList();
  List<GraphIssue> get warnings =>
      issues.where((i) => i.severity == IssueSeverity.warning).toList();
}

class GraphValidator {
  const GraphValidator();

  /// 校验整张图（结构 + 语义完整性）。
  GraphValidationReport validate(KnowledgeGraph graph) {
    final issues = <GraphIssue>[];

    for (final node in graph.nodes.values) {
      issues.addAll(validateNode(node));
    }

    final seenRelations = <Object>{};
    final aliasOwners = <String, String>{};
    for (final node in graph.nodes.values) {
      final names = <String>{
        node.canonicalName,
        if (node.displayName != null) node.displayName!,
        ...node.aliases,
      };
      for (final name in names) {
        final key = NameNormalizer.normalize(name);
        if (key.isEmpty) continue;
        final previous = aliasOwners[key];
        if (previous != null && previous != node.id) {
          issues.add(GraphIssue(IssueSeverity.warning, 'alias-ambiguous',
              '规范名称 $key 同时指向 $previous 与 ${node.id}，需要语境选择'));
        } else {
          aliasOwners[key] = node.id;
        }
      }
    }
    for (final edge in graph.edges.values) {
      issues.addAll(validateEdge(graph, edge));
      if (!seenRelations.add(edge.relationKey)) {
        issues.add(GraphIssue(IssueSeverity.error, 'dup-relation',
            '重复关系边: ${edge.id} (${edge.sourceNodeId}→${edge.targetNodeId})'));
      }
    }
    issues.addAll(graph.checkInvariants().map((message) => GraphIssue(
        IssueSeverity.error, 'graph-invariant', message)));
    return GraphValidationReport(issues);
  }

  /// 校验单个节点的字段完整性。
  List<GraphIssue> validateNode(GraphNode node) {
    final issues = <GraphIssue>[];
    if (node.id.isEmpty) {
      issues.add(const GraphIssue(
          IssueSeverity.error, 'node-empty-id', '节点 ID 为空'));
    }
    if (node.canonicalName.trim().isEmpty) {
      issues.add(GraphIssue(IssueSeverity.error, 'node-empty-name',
          '节点 ${node.id} 缺少规范名'));
    }
    if (node.type == NodeType.proposition) {
      // 任务书 §4.2：命题必须包含完整条件与结论。
      if (node.assumptions.isEmpty) {
        issues.add(GraphIssue(IssueSeverity.error, 'prop-no-assumptions',
            '命题 ${node.name}(${node.id}) 缺少假设条件'));
      }
      if (node.conclusions.isEmpty) {
        issues.add(GraphIssue(IssueSeverity.error, 'prop-no-conclusions',
            '命题 ${node.name}(${node.id}) 缺少数学结论'));
      }
      if (node.formalContent.trim().isEmpty) {
        issues.add(GraphIssue(IssueSeverity.error, 'prop-no-formal',
            '命题 ${node.name}(${node.id}) 缺少严格陈述'));
      }
    }
    if (node.type == NodeType.definition &&
        node.formalContent.trim().isEmpty) {
      issues.add(GraphIssue(IssueSeverity.warning, 'def-no-formal',
          '定义 ${node.name}(${node.id}) 缺少正式定义文本'));
    }
    // ID 不得是展示名的简单拼接（启发式：与规范键相同则报警告）。
    if (node.id == node.canonicalName || node.id == node.displayName) {
      issues.add(GraphIssue(IssueSeverity.warning, 'id-from-name',
          '节点 ${node.id} 的 ID 疑似由展示名直接生成'));
    }
    return issues;
  }

  /// 校验单条边的语义合法性。
  List<GraphIssue> validateEdge(KnowledgeGraph graph, GraphEdge edge) {
    final issues = <GraphIssue>[];
    if (edge.id.trim().isEmpty) {
      issues.add(const GraphIssue(
          IssueSeverity.error, 'edge-empty-id', '边 ID 为空'));
    }
    if (edge.sourceNodeId == edge.targetNodeId) {
      issues.add(GraphIssue(
          IssueSeverity.error, 'self-loop', '边 ${edge.id} 存在自环'));
    }
    final src = graph.nodeById(edge.sourceNodeId);
    final dst = graph.nodeById(edge.targetNodeId);
    if (src == null || dst == null) {
      issues.add(GraphIssue(IssueSeverity.error, 'edge-dangling',
          '边 ${edge.id} 引用了不存在的节点'));
      return issues;
    }
    if (edge.explanation.trim().isEmpty) {
      issues.add(GraphIssue(IssueSeverity.error, 'edge-no-explanation',
          '边 ${edge.id} (${src.name}→${dst.name}) 缺少关系解释'));
    }
    if (edge.confidence < 0 || edge.confidence > 1) {
      issues.add(GraphIssue(IssueSeverity.error, 'edge-bad-confidence',
          '边 ${edge.id} 置信度越界: ${edge.confidence}'));
    }

    // 任务书 §5.3：V1 不创建 proposition → definition 的有向依赖。
    if (edge.type == EdgeType.dependency &&
        src.type == NodeType.proposition &&
        dst.type == NodeType.definition) {
      issues.add(GraphIssue(IssueSeverity.error, 'prop-to-def-dep',
          '边 ${edge.id} 违反规则: 命题→定义的有向依赖 (V1 禁止)'));
    }
    return issues;
  }

  /// 校验一对节点间是否允许新建某类型的边（供合并器/AI 层调用）。
  List<GraphIssue> checkNewRelation(
      KnowledgeGraph graph, GraphEdge candidate) {
    final issues = validateEdge(graph, candidate);
    if (issues.any((i) => i.severity == IssueSeverity.error)) return issues;
    if (graph.containsRelation(candidate)) {
      issues.add(GraphIssue(IssueSeverity.error, 'relation-exists',
          '关系已存在: ${candidate.sourceNodeId}→${candidate.targetNodeId}'
          ' (${candidate.type.name})'));
    }
    return issues;
  }
}
