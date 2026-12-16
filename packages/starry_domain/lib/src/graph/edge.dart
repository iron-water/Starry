/// 图边模型 —— 对应任务书第 5、6 节。
///
/// 严格只有两个语义类别：
///   dependency（有向：基础 → 后续）
///   related    （无向：source/target 仅用于存储，无数学方向）

library;

import 'node.dart' show ReviewStatus;

enum EdgeType { dependency, related }

class GraphEdge {
  const GraphEdge({
    required this.id,
    required this.sourceNodeId,
    required this.targetNodeId,
    required this.type,
    this.explanation = '',
    this.confidence = 1.0,
    this.reviewStatus = ReviewStatus.seed,
    required this.createdAt,
  });

  final String id;
  final String sourceNodeId;
  final String targetNodeId;
  final EdgeType type;

  /// 该关系成立的具体数学解释（创建门槛之一）。
  final String explanation;

  /// 置信度元数据（0..1），不是新的关系类型。
  final double confidence;

  final ReviewStatus reviewStatus;
  final DateTime createdAt;

  /// 方向固定：基础 → 后续。related 边不具数学方向。
  bool get isDirected => type == EdgeType.dependency;

  /// 规范化关系键，用于去重。
  ///
  /// - dependency：有序 (source→target, type)；
  /// - related：无序端点对（反向存储视为重复）。
  Object get relationKey => type == EdgeType.dependency
      ? ('dep', sourceNodeId, targetNodeId)
      : ('rel', orderedPair(sourceNodeId, targetNodeId));

  /// 无向关系的规范化端点对（字典序），related 边的去重锚点。
  static (String, String) orderedPair(String a, String b) =>
      a.compareTo(b) <= 0 ? (a, b) : (b, a);

  /// 判断是否与另一条边表达「等价关系」（同类型、同端点方向性）。
  bool sameRelationAs(GraphEdge other) => relationKey == other.relationKey;

  Map<String, dynamic> toJson() => {
        'id': id,
        'sourceNodeId': sourceNodeId,
        'targetNodeId': targetNodeId,
        'type': type.name,
        'explanation': explanation,
        'confidence': confidence,
        'reviewStatus': reviewStatus.name,
        'createdAt': createdAt.toIso8601String(),
      };

  factory GraphEdge.fromJson(Map<String, dynamic> json) => GraphEdge(
        id: json['id'] as String,
        sourceNodeId: json['sourceNodeId'] as String,
        targetNodeId: json['targetNodeId'] as String,
        type: EdgeType.values.byName(json['type'] as String),
        explanation: json['explanation'] as String? ?? '',
        confidence: (json['confidence'] as num?)?.toDouble() ?? 1.0,
        reviewStatus: ReviewStatus.values
            .byName(json['reviewStatus'] as String? ?? 'seed'),
        createdAt: DateTime.parse(json['createdAt'] as String),
      );
}
