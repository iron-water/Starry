/// 图节点模型 —— 对应任务书第 3、4、6 节。
///
/// 仅允许两种基本节点类型：definition / proposition。
/// 本文件为纯 Dart 领域模型，不依赖 Flutter。
library;

enum NodeType { definition, proposition }

/// 来源状态（任务书 §6）：seed / aiGenerated / userReviewed。
/// 注意：该状态不代表数学正确性证明。
enum ReviewStatus { seed, aiGenerated, userReviewed }

/// 定义约定标签（任务书 §3.1 不等价定义）。
enum ConventionTag { standard, nonstandard, contextSpecific }

/// 具有独立数学意义的数学知识节点。
///
/// - 定义节点：仅使用 summary / formalContent / equivalentForms / examples 等；
/// - 命题节点：必须完整填写 assumptions 与 conclusions（任务书 §4.2）。
class GraphNode {
  GraphNode({
    required this.id,
    required this.type,
    required this.canonicalName,
    this.displayName,
    List<String> aliases = const [],
    this.summary = '',
    this.formalContent = '',
    List<String> assumptions = const [],
    List<String> conclusions = const [],
    List<String> equivalentForms = const [],
    this.context = '',
    List<String> domainTags = const [],
    this.conventionTag = ConventionTag.standard,
    List<String> examples = const [],
    this.remarks = '',
    this.reviewStatus = ReviewStatus.seed,
    required this.createdAt,
    required this.updatedAt,
  })  : aliases = List.unmodifiable(aliases),
        assumptions = List.unmodifiable(assumptions),
        conclusions = List.unmodifiable(conclusions),
        equivalentForms = List.unmodifiable(equivalentForms),
        domainTags = List.unmodifiable(domainTags),
        examples = List.unmodifiable(examples);

  /// 稳定唯一 ID，禁止由展示名称简单拼接生成。
  final String id;
  final NodeType type;

  /// 规范名（去重锚点之一）。
  final String canonicalName;

  /// 展示名（缺省回退为 canonicalName）。
  final String? displayName;

  /// 别名。同一概念的别名不得创建独立副本。
  final List<String> aliases;

  /// 简洁解释。
  final String summary;

  /// 严格陈述 / 正式定义。
  final String formalContent;

  /// 命题假设条件（definition 节点可空）。
  final List<String> assumptions;

  /// 命题结论。
  final List<String> conclusions;

  /// 等价定义/等价表述（同属一个节点，不另建副本）。
  final List<String> equivalentForms;

  /// 数学语境限定，例如「不带乘法单位元的环约定」。
  final String context;

  /// 领域标签，例如 group_theory。
  final List<String> domainTags;

  /// 定义约定标签。
  final ConventionTag conventionTag;

  /// 典型例子。
  final List<String> examples;

  /// 重要说明。
  final String remarks;

  final ReviewStatus reviewStatus;
  final DateTime createdAt;
  final DateTime updatedAt;

  String get name => displayName ?? canonicalName;

  GraphNode copyWith({
    String? displayName,
    List<String>? aliases,
    String? summary,
    String? formalContent,
    List<String>? assumptions,
    List<String>? conclusions,
    List<String>? equivalentForms,
    String? context,
    List<String>? domainTags,
    ConventionTag? conventionTag,
    List<String>? examples,
    String? remarks,
    ReviewStatus? reviewStatus,
    DateTime? updatedAt,
  }) {
    return GraphNode(
      id: id,
      type: type,
      canonicalName: canonicalName,
      displayName: displayName ?? this.displayName,
      aliases: aliases ?? this.aliases,
      summary: summary ?? this.summary,
      formalContent: formalContent ?? this.formalContent,
      assumptions: assumptions ?? this.assumptions,
      conclusions: conclusions ?? this.conclusions,
      equivalentForms: equivalentForms ?? this.equivalentForms,
      context: context ?? this.context,
      domainTags: domainTags ?? this.domainTags,
      conventionTag: conventionTag ?? this.conventionTag,
      examples: examples ?? this.examples,
      remarks: remarks ?? this.remarks,
      reviewStatus: reviewStatus ?? this.reviewStatus,
      createdAt: createdAt,
      updatedAt: updatedAt ?? this.updatedAt,
    );
  }

  GraphNode mergeAliases(Iterable<String> extra) {
    final merged = {...aliases, ...extra};
    merged.remove(canonicalName);
    return copyWith(aliases: merged.toList()..sort());
  }

  Map<String, dynamic> toJson() => {
        'id': id,
        'type': type.name,
        'canonicalName': canonicalName,
        if (displayName != null) 'displayName': displayName,
        'aliases': aliases,
        'summary': summary,
        'formalContent': formalContent,
        'assumptions': assumptions,
        'conclusions': conclusions,
        'equivalentForms': equivalentForms,
        'context': context,
        'domainTags': domainTags,
        'conventionTag': conventionTag.name,
        'examples': examples,
        'remarks': remarks,
        'reviewStatus': reviewStatus.name,
        'createdAt': createdAt.toIso8601String(),
        'updatedAt': updatedAt.toIso8601String(),
      };

  factory GraphNode.fromJson(Map<String, dynamic> json) => GraphNode(
        id: json['id'] as String,
        type: NodeType.values.byName(json['type'] as String),
        canonicalName: json['canonicalName'] as String,
        displayName: json['displayName'] as String?,
        aliases: (json['aliases'] as List? ?? []).cast<String>(),
        summary: json['summary'] as String? ?? '',
        formalContent: json['formalContent'] as String? ?? '',
        assumptions: (json['assumptions'] as List? ?? []).cast<String>(),
        conclusions: (json['conclusions'] as List? ?? []).cast<String>(),
        equivalentForms:
            (json['equivalentForms'] as List? ?? []).cast<String>(),
        context: json['context'] as String? ?? '',
        domainTags: (json['domainTags'] as List? ?? []).cast<String>(),
        conventionTag: ConventionTag.values
            .byName(json['conventionTag'] as String? ?? 'standard'),
        examples: (json['examples'] as List? ?? []).cast<String>(),
        remarks: json['remarks'] as String? ?? '',
        reviewStatus: ReviewStatus.values
            .byName(json['reviewStatus'] as String? ?? 'seed'),
        createdAt: DateTime.parse(json['createdAt'] as String),
        updatedAt: DateTime.parse(json['updatedAt'] as String),
      );
}
