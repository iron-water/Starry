/// 内存图谱存储 —— 对应任务书 §6 GraphRepository。
///
/// 结构：nodes / edges / 邻接索引 / 别名索引。
/// 纯 Dart，可独立测试；持久化与渲染在其它层。

library;

import 'edge.dart';

import 'node.dart';

import 'normalization/name_normalizer.dart';

/// 一次局部视图：某节点的邻居分组。
class NodeNeighborhood {
  const NodeNeighborhood({
    required this.prerequisites,
    required this.successors,
    required this.related,
  });

  /// 指向本节点的 dependency 来源（本节点的前置）。
  final List<GraphNode> prerequisites;

  /// 本节点 dependency 指向的目标（本节点的后续）。
  final List<GraphNode> successors;

  /// related 关联节点（跨类型等无向关系）。
  final List<GraphNode> related;

  int get total => prerequisites.length + successors.length + related.length;
}

class KnowledgeGraph {
  KnowledgeGraph();

  final Map<String, GraphNode> _nodes = {};
  final Map<String, GraphEdge> _edges = {};

  /// dependency 出边：source → edgeIds
  final Map<String, Set<String>> _depOut = {};
  // dependency 入边：target → edgeIds
  final Map<String, Set<String>> _depIn = {};
  // related 邻接（双向索引，同一端点集合）
  final Map<String, Set<String>> _relAdj = {};

  /// 规范化关系键 → edgeId，供 containsRelation / findRelation 做 O(1) 去重。
  final Map<Object, String> _relationIndex = {};

  /// 仅保存无歧义的规范名 → nodeId（含别名）。
  final Map<String, String> _aliasIndex = {};
  /// 同一规范键对应多个语境时保留全部候选，避免静默覆盖。
  final Map<String, Set<String>> _aliasCandidates = {};
  int _version = 0;

  /// 每次成功写入递增，用于渲染缓存失效。
  int get version => _version;

  // ── 查询 ──────────────────────────────────────────────

  Map<String, GraphNode> get nodes => Map.unmodifiable(_nodes);
  Map<String, GraphEdge> get edges => Map.unmodifiable(_edges);
  int get nodeCount => _nodes.length;
  int get edgeCount => _edges.length;

  GraphNode? nodeById(String id) => _nodes[id];

  /// 通过 ID、规范名、展示名或别名定位节点（返回 null 表示未命中）。
  GraphNode? resolve(String nameOrId) {
    final direct = _nodes[nameOrId];
    if (direct != null) return direct;
    final key = NameNormalizer.normalize(nameOrId);
    final id = _aliasIndex[key];
    return id == null ? null : _nodes[id];
  }

  /// 返回同一规范键下的所有候选节点，用于处理语境歧义。
  List<GraphNode> resolveAll(String nameOrId) {
    final direct = _nodes[nameOrId];
    if (direct != null) return [direct];
    final key = NameNormalizer.normalize(nameOrId);
    return (_aliasCandidates[key] ?? const <String>{})
        .map((id) => _nodes[id])
        .whereType<GraphNode>()
        .toList(growable: false);
  }

  /// 模糊搜索：规范名/展示名/别名包含规范化子串即命中。
  /// 双键匹配：同义映射键 + 原始键（"cyclic" 可命中 "cyclic group"）。
  List<GraphNode> search(String query, {int limit = 20}) {
    final qSyn = NameNormalizer.normalize(query);
    final qRaw = NameNormalizer.normalize(query, applySynonyms: false);
    if (qRaw.isEmpty && qSyn.isEmpty) return const [];
    final scored = <(GraphNode, int)>[];
    for (final node in _nodes.values) {
      int score = -1;
      final names = <String>{
        node.canonicalName,
        if (node.displayName != null) node.displayName!,
        ...node.aliases,
      };
      for (final n in names) {
        final keys = {
          NameNormalizer.normalize(n),
          NameNormalizer.normalize(n, applySynonyms: false),
        };
        for (final k in keys) {
          if (k.isEmpty) continue;
          for (final q in {qSyn, qRaw}) {
            if (q.isEmpty) continue;
            if (k == q) {
              score = 100;
            } else if (k.startsWith(q) && score < 60) {
              score = 60;
            } else if (k.contains(q) && score < 30) {
              score = 30;
            }
          }
        }
        if (score == 100) break;
      }
      if (score >= 0) scored.add((node, score));
    }
    scored.sort((a, b) => b.$2.compareTo(a.$2));
    return scored.take(limit).map((e) => e.$1).toList();
  }

  /// 前置：dependency 指向本节点的来源节点。
  List<GraphNode> prerequisitesOf(String nodeId) =>
      _depIn[nodeId]
          ?.map((eid) => _nodes[_edges[eid]!.sourceNodeId])
          .whereType<GraphNode>()
          .toList() ??
      const [];

  /// 后续：本节点 dependency 指向的目标节点。
  List<GraphNode> successorsOf(String nodeId) =>
      _depOut[nodeId]
          ?.map((eid) => _nodes[_edges[eid]!.targetNodeId])
          .whereType<GraphNode>()
          .toList() ??
      const [];

  /// related 关联节点。
  List<GraphNode> relatedOf(String nodeId) => _relAdj[nodeId]
          ?.map((eid) {
            final e = _edges[eid]!;
            final other = e.sourceNodeId == nodeId
                ? e.targetNodeId
                : e.sourceNodeId;
            return _nodes[other];
          })
          .whereType<GraphNode>()
          .toList() ??
      const [];

  /// 与某节点相连的全部边（含入边与 related）。
  List<GraphEdge> edgesIncidentTo(String nodeId) {
    final ids = <String>{
      ...?_depOut[nodeId],
      ...?_depIn[nodeId],
      ...?_relAdj[nodeId],
    };
    return ids.map((e) => _edges[e]!).toList();
  }

  NodeNeighborhood neighborhoodOf(String nodeId) => NodeNeighborhood(
        prerequisites: prerequisitesOf(nodeId),
        successors: successorsOf(nodeId),
        related: relatedOf(nodeId),
      );

  /// 是否存在等价关系边（dependency 按方向、related 无序比较）。
  ///
  /// 走 [_relationIndex]，O(1)。历史实现是 `_edges.values.any`，在 1000 节点 / 
  /// 数千边的规模下每次 upsertEdge 都退化为全表扫描（整图 fromJson 为 O(E²)）。
  bool containsRelation(GraphEdge edge) =>
      _relationIndex.containsKey(edge.relationKey);

  /// 按 (类型, 端点) 查找已有关系边：dependency 严格有序 (a→b)，
  /// related 任一方向都可命中。O(1)。
  GraphEdge? findRelation(EdgeType type, String a, String b) {
    final key = type == EdgeType.dependency
        ? ('dep', a, b)
        : ('rel', GraphEdge.orderedPair(a, b));
    final id = _relationIndex[key];
    if (id != null) return _edges[id];
    return null;
  }

  // ── 写入 ──────────────────────────────────────────────

  /// 插入节点并登记别名索引。同 ID 只能替换完全相同身份的节点。
  void upsertNode(GraphNode node, {bool allowReplace = true}) {
    final previous = _nodes[node.id];
    if (previous != null && !allowReplace) {
      throw StateError('Duplicate node ID: ${node.id}');
    }
    if (previous != null &&
        (previous.type != node.type ||
            NameNormalizer.normalize(previous.canonicalName) !=
                NameNormalizer.normalize(node.canonicalName) ||
            previous.context != node.context ||
            previous.conventionTag != node.conventionTag)) {
      throw StateError('Node ID conflict: ${node.id}');
    }
    if (previous != null) _removeNodeAliases(previous);
    _nodes[node.id] = node;
    _reindexAliases(node);
    _version++;
  }

  /// 插入边并维护邻接索引。替换同 ID 边时先清理旧索引。
  void upsertEdge(GraphEdge edge, {bool allowReplace = true}) {
    if (edge.sourceNodeId == edge.targetNodeId) {
      throw ArgumentError('Self-loop is forbidden: ${edge.id}');
    }
    if (!_nodes.containsKey(edge.sourceNodeId) ||
        !_nodes.containsKey(edge.targetNodeId)) {
      throw ArgumentError('Edge ${edge.id} references missing node(s): '
          '${edge.sourceNodeId} -> ${edge.targetNodeId}');
    }
    final previous = _edges[edge.id];
    if (previous != null && !allowReplace) {
      throw StateError('Duplicate edge ID: ${edge.id}');
    }
    // Replacing an edge under the same id is allowed: the old indexes are
    // removed below, so the graph never keeps a stale adjacency entry. A
    // *different* id describing an existing relation is still a duplicate.
    if (containsRelation(edge) && previous?.relationKey != edge.relationKey) {
      throw StateError('Duplicate relation: ${edge.relationKey}');
    }
    if (previous != null) {
      _removeEdgeFromIndexes(previous);
      _relationIndex.remove(previous.relationKey);
    }
    _edges[edge.id] = edge;
    _addEdgeToIndexes(edge);
    _relationIndex[edge.relationKey] = edge.id;
    _version++;
  }

  void removeNode(String id) {
    for (final e in edgesIncidentTo(id).toList()) {
      removeEdge(e.id);
    }
    final node = _nodes.remove(id);
    if (node != null) {
      _removeNodeAliases(node);
      _version++;
    }
  }

  void removeEdge(String edgeId) {
    final e = _edges.remove(edgeId);
    if (e == null) return;
    _removeEdgeFromIndexes(e);
    if (_relationIndex[e.relationKey] == edgeId) {
      _relationIndex.remove(e.relationKey);
    }
    _version++;
  }

  void _removeNodeAliases(GraphNode node) {
    final names = <String>{
      node.canonicalName,
      if (node.displayName != null) node.displayName!,
      ...node.aliases,
    };
    for (final name in names) {
      final key = NameNormalizer.normalize(name);
      final ids = _aliasCandidates[key];
      ids?.remove(node.id);
      if (ids == null || ids.isEmpty) {
        _aliasCandidates.remove(key);
        _aliasIndex.remove(key);
      } else if (ids.length == 1) {
        _aliasIndex[key] = ids.single;
      } else {
        _aliasIndex.remove(key);
      }
    }
  }

  void _reindexAliases(GraphNode node) {
    final names = <String>{
      node.canonicalName,
      if (node.displayName != null) node.displayName!,
      ...node.aliases,
    };
    for (final n in names) {
      final key = NameNormalizer.normalize(n);
      if (key.isEmpty) continue;
      final ids = _aliasCandidates.putIfAbsent(key, () => <String>{});
      ids.add(node.id);
      if (ids.length == 1) {
        _aliasIndex[key] = node.id;
      } else {
        _aliasIndex.remove(key);
      }
    }
  }

  void _addEdgeToIndexes(GraphEdge edge) {
    if (edge.type == EdgeType.dependency) {
      _depOut.putIfAbsent(edge.sourceNodeId, () => {}).add(edge.id);
      _depIn.putIfAbsent(edge.targetNodeId, () => {}).add(edge.id);
    } else {
      _relAdj.putIfAbsent(edge.sourceNodeId, () => {}).add(edge.id);
      _relAdj.putIfAbsent(edge.targetNodeId, () => {}).add(edge.id);
    }
  }

  void _removeEdgeFromIndexes(GraphEdge edge) {
    final indexes = edge.type == EdgeType.dependency
        ? <Map<String, Set<String>>>[_depOut, _depIn]
        : <Map<String, Set<String>>>[_relAdj];
    for (final index in indexes) {
      final endpoints = edge.type == EdgeType.dependency
          ? [edge.sourceNodeId, edge.targetNodeId]
          : [edge.sourceNodeId, edge.targetNodeId];
      for (final endpoint in endpoints) {
        index[endpoint]?.remove(edge.id);
        if (index[endpoint]?.isEmpty ?? false) index.remove(endpoint);
      }
    }
  }

  /// 检查节点、边、邻接和别名索引的一致性。
  List<String> checkInvariants() {
    final issues = <String>[];
    for (final edge in _edges.values) {
      final indexed = edge.type == EdgeType.dependency
          ? (_depOut[edge.sourceNodeId]?.contains(edge.id) ?? false) &&
              (_depIn[edge.targetNodeId]?.contains(edge.id) ?? false)
          : (_relAdj[edge.sourceNodeId]?.contains(edge.id) ?? false) &&
              (_relAdj[edge.targetNodeId]?.contains(edge.id) ?? false);
      if (!indexed) {
        issues.add('index-missing: 边 ${edge.id} 未完整登记到邻接索引');
      }
    }
    for (final index in <Map<String, Set<String>>>[
      _depOut,
      _depIn,
      _relAdj,
    ]) {
      for (final entry in index.entries) {
        for (final edgeId in entry.value) {
          if (!_edges.containsKey(edgeId)) {
            issues.add(
                'index-dangling: 索引 ${entry.key} 引用了不存在的边 $edgeId');
          }
        }
      }
    }
    for (final entry in _aliasIndex.entries) {
      if (!(_aliasCandidates[entry.key]?.contains(entry.value) ?? false)) {
        issues.add('alias-index-mismatch: 别名索引 ${entry.key} 与候选集合不一致');
      }
    }
    // 关系索引：每条边都必须登记，且不能残留已删除的边。
    for (final edge in _edges.values) {
      if (_relationIndex[edge.relationKey] != edge.id) {
        issues.add(
            'relation-index-missing: 边 ${edge.id} 的关系键未登记到去重索引');
      }
    }
    for (final entry in _relationIndex.entries) {
      if (!_edges.containsKey(entry.value)) {
        issues.add(
            'relation-index-dangling: 去重索引 ${entry.key} 引用了不存在的边 ${entry.value}');
      }
    }
    return issues;
  }

  // ── 序列化（持久化层统一出入口） ─────────────────────────

  Map<String, dynamic> toJson() => {
        'nodes': _nodes.values.map((n) => n.toJson()).toList(),
        'edges': _edges.values.map((e) => e.toJson()).toList(),
      };

  factory KnowledgeGraph.fromJson(Map<String, dynamic> json) {
    final g = KnowledgeGraph();
    for (final n in (json['nodes'] as List? ?? [])) {
      g.upsertNode(GraphNode.fromJson(n as Map<String, dynamic>), allowReplace: false);
    }
    for (final e in (json['edges'] as List? ?? [])) {
      g.upsertEdge(GraphEdge.fromJson(e as Map<String, dynamic>), allowReplace: false);
    }
    return g;
  }

  /// Replaces the current graph with a validated snapshot.
  /// Used by repository transactions after all candidate changes pass.
  void replaceWith(KnowledgeGraph snapshot) {
    _nodes
      ..clear()
      ..addAll(snapshot._nodes);
    _edges
      ..clear()
      ..addAll(snapshot._edges);
    _depOut
      ..clear()
      ..addAll(snapshot._depOut.map((key, value) => MapEntry(key, {...value})));
    _depIn
      ..clear()
      ..addAll(snapshot._depIn.map((key, value) => MapEntry(key, {...value})));
    _relAdj
      ..clear()
      ..addAll(snapshot._relAdj.map((key, value) => MapEntry(key, {...value})));
    _relationIndex
      ..clear()
      ..addAll(snapshot._relationIndex);
    _aliasIndex
      ..clear()
      ..addAll(snapshot._aliasIndex);
    _aliasCandidates
      ..clear()
      ..addAll(snapshot._aliasCandidates.map(
          (key, value) => MapEntry(key, {...value})));
    _version++;
  }
}
