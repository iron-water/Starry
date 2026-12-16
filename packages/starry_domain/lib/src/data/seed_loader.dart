/// 种子数据加载器 —— 将 assets/seed/*.json 载入为 KnowledgeGraph。
///
/// 种子 JSON 是唯一事实源；加载后必须经过 GraphValidator 全量校验，
/// 以保证内置图满足与 AI 生成内容相同的约束。

library;

import 'dart:convert';


import '../graph/edge.dart';

import '../graph/graph.dart';

import '../graph/node.dart';

import '../graph/validation/graph_validator.dart';

/// 种子文件的纯解析 DTO（不依赖 Flutter asset bundle，便于测试）。
class SeedParseException implements Exception {
  const SeedParseException(this.code, this.path, this.message);

  final String code;
  final String path;
  final String message;

  @override
  String toString() => 'SeedParseException($code at $path): $message';
}

class SeedParser {
  const SeedParser({this.defaultTime});

  /// 解析出的节点/边共用的时间戳（测试时可注入确定性时间）。
  final DateTime? defaultTime;

  KnowledgeGraph parse(String jsonText) {
    final decoded = jsonDecode(jsonText);
    if (decoded is! Map) {
      throw const SeedParseException('root-type', r'$', '根节点必须是对象');
    }
    final data = decoded.cast<String, dynamic>();
    final version = data['version'];
    final domain = data['domain'];
    final rawNodes = data['nodes'];
    final rawEdges = data['edges'];
    if (version is! int || version < 1) {
      throw const SeedParseException('version', r'$.version', '缺少有效版本');
    }
    if (domain is! String || domain.trim().isEmpty) {
      throw const SeedParseException('domain', r'$.domain', '缺少领域');
    }
    if (rawNodes is! List || rawNodes.isEmpty) {
      throw const SeedParseException('nodes', r'$.nodes', '节点列表不能为空');
    }
    if (rawEdges is! List) {
      throw const SeedParseException('edges', r'$.edges', '边列表必须存在');
    }
    final now = defaultTime ?? DateTime.now().toUtc();
    final graph = KnowledgeGraph();
    final nodeIds = <String>{};
    final edgeIds = <String>{};

    for (var index = 0; index < rawNodes.length; index++) {
      final raw = rawNodes[index];
      if (raw is! Map) {
        throw SeedParseException('node-type', '\$.nodes[$index]', '节点必须是对象');
      }
      final m = raw.cast<String, dynamic>();
      final id = m['id'];
      if (id is! String || id.trim().isEmpty) {
        throw SeedParseException('node-id', r'$.nodes[$index].id', '节点 ID 无效');
      }
      if (!nodeIds.add(id)) {
        throw SeedParseException('duplicate-node-id', r'$.nodes[$index].id', '节点 ID 重复: $id');
      }
      graph.upsertNode(GraphNode(
        id: id,
        type: NodeType.values.byName(m['type'] as String),
        canonicalName: m['canonicalName'] as String,
        displayName: m['displayName'] as String?,
        aliases: (m['aliases'] as List? ?? []).cast<String>(),
        summary: m['summary'] as String? ?? '',
        formalContent: m['formalContent'] as String? ?? '',
        assumptions: (m['assumptions'] as List? ?? []).cast<String>(),
        conclusions: (m['conclusions'] as List? ?? []).cast<String>(),
        equivalentForms:
            (m['equivalentForms'] as List? ?? []).cast<String>(),
        context: m['context'] as String? ?? '',
        domainTags: (m['domainTags'] as List? ?? []).cast<String>(),
        conventionTag: ConventionTag.values
            .byName(m['conventionTag'] as String? ?? 'standard'),
        examples: (m['examples'] as List? ?? []).cast<String>(),
        remarks: m['remarks'] as String? ?? '',
        reviewStatus: ReviewStatus.values
            .byName(m['reviewStatus'] as String? ?? 'seed'),
        createdAt: now,
        updatedAt: now,
      ));
    }

    for (var index = 0; index < rawEdges.length; index++) {
      final raw = rawEdges[index];
      if (raw is! Map) {
        throw SeedParseException('edge-type', r'$.edges[$index]', '边必须是对象');
      }
      final m = raw.cast<String, dynamic>();
      final id = m['id'];
      if (id is! String || id.trim().isEmpty) {
        throw SeedParseException('edge-id', r'$.edges[$index].id', '边 ID 无效');
      }
      if (!edgeIds.add(id)) {
        throw SeedParseException('duplicate-edge-id', r'$.edges[$index].id', '边 ID 重复: $id');
      }
      final source = m['source'];
      final target = m['target'];
      if (source is! String || target is! String) {
        throw SeedParseException('edge-endpoints', r'$.edges[$index]', '边端点无效');
      }
      graph.upsertEdge(GraphEdge(
        id: id,
        sourceNodeId: source,
        targetNodeId: target,
        type: EdgeType.values.byName(m['type'] as String),
        explanation: m['explanation'] as String? ?? '',
        confidence: (m['confidence'] as num?)?.toDouble() ?? 1.0,
        reviewStatus: ReviewStatus.values
            .byName(m['reviewStatus'] as String? ?? 'seed'),
        createdAt: now,
      ));
    }
    return graph;
  }
}

/// 资产加载（依赖 Flutter，运行时使用）。
class SeedLoader {
  const SeedLoader({required this.loadAssetText});

  /// 注入资产读取函数，例如 `rootBundle.loadString`。
  final Future<String> Function(String path) loadAssetText;

  static const String groupTheoryAsset = 'assets/seed/group_theory_v1.json';

  Future<KnowledgeGraph> loadGroupTheory() async {
    final text = await loadAssetText(groupTheoryAsset);
    final graph = const SeedParser().parse(text);
    final report = const GraphValidator().validate(graph);
    if (!report.isValid) {
      throw StateError(
        'Seed graph failed validation:\n'
        '${report.errors.map((e) => e.toString()).join('\n')}',
      );
    }
    return graph;
  }
}
