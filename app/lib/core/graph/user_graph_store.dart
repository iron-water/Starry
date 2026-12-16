import 'dart:convert';
import 'dart:io';

import 'package:starry_domain/starry_domain.dart';

import '../vault/atomic_file.dart';

/// Where the mutable graph lives on disk.
class GraphStorePaths {
  GraphStorePaths._();

  /// `.starry/graph.json` under the vault/data root — the graph belongs to the
  /// user's data and is NOT part of any single note.
  static String graphFileFor(String vaultRoot) {
    final normalized = vaultRoot.replaceAll(r'\', '/');
    return '$normalized/.starry/graph.json';
  }

  /// Legacy SGline graph path, read automatically when `.starry/graph.json`
  /// does not exist yet.
  static String legacyGraphFileFor(String vaultRoot) {
    final normalized = vaultRoot.replaceAll(r'\', '/');
    return '$normalized/.sgline/graph.json';
  }
}

/// A graph the user owns and edits: loaded once from the bundled seed on first
/// run, then persisted as a `GraphSnapshot` and mutated only through
/// [GraphEditService]-style operations that validate before writing.
///
/// Persistence contract (per the SGline task spec §6.1):
/// - reopening the app keeps nodes, edges and focus state;
/// - the graph is never regenerated from the seed once a user file exists;
/// - a corrupt file falls back to the seed rather than crashing (the corrupt
///   file is kept beside the new one as `graph.json.corrupt` for inspection).
class UserGraphStore {
  UserGraphStore._(this._file, this.graph, this.state, {required this.fromSeed})
    : _lastSaved = _encode(graph, state);

  final File _file;
  KnowledgeGraph graph;
  AppStateSnapshot state;

  /// True when this session is running on a fresh seed copy (no user file yet
  /// or the previous file was corrupt). The first edit persists a full copy.
  final bool fromSeed;

  String _lastSaved;
  bool _dirty = false;

  /// JSON encoding of the in-memory state right now — used by tests.
  static String _encode(KnowledgeGraph graph, AppStateSnapshot state) =>
      jsonEncode(
        GraphSnapshot(
          schemaVersion: GraphSnapshot.currentSchemaVersion,
          graph: graph,
          state: state,
        ).toJson(),
      );

  /// Loads the user graph, seeding from the bundled group-theory graph on
  /// first run. [loadSeed] is injectable for tests and for the app's
  /// `rootBundle`-based loader.
  static Future<UserGraphStore> load(
    String vaultRoot, {
    required Future<KnowledgeGraph> Function() loadSeed,
  }) async {
    final file = File(GraphStorePaths.graphFileFor(vaultRoot));
    final legacyFile = File(GraphStorePaths.legacyGraphFileFor(vaultRoot));
    final source = await file.exists()
        ? file
        : (await legacyFile.exists() ? legacyFile : file);
    if (await source.exists()) {
      try {
        final raw = await source.readAsString();
        final json = jsonDecode(raw) as Map<String, dynamic>;
        final snapshot = GraphSnapshot.fromJson(json);
        return UserGraphStore._(
          file,
          snapshot.graph,
          snapshot.state,
          fromSeed: false,
        ).._lastSaved = raw;
      } on FormatException {
        await _quarantine(source);
      } on FileSystemException {
        await _quarantine(source);
      } on TypeError {
        await _quarantine(source);
      }
    }
    final seed = await loadSeed();
    return UserGraphStore._(
      file,
      seed,
      const AppStateSnapshot(),
      fromSeed: true,
    );
  }

  static Future<void> _quarantine(File file) async {
    try {
      final corrupt = File('${file.path}.corrupt');
      if (await corrupt.exists()) await corrupt.delete();
      await file.rename(corrupt.path);
    } on FileSystemException {
      // Best effort only; the seed copy below is the source of truth now.
    }
  }

  bool get isDirty => _dirty;

  String get pendingJson => _encode(graph, state);

  // ── state (focus) ────────────────────────────────────────

  /// Records the concept the user is currently looking at, so re-entering the
  /// graph page restores it. Persisted lazily with the next save.
  void setFocusedNode(String? nodeId) {
    if (state.focusedNodeId == nodeId) return;
    state = AppStateSnapshot(
      focusedNodeId: nodeId,
      rootNodeId: state.rootNodeId ?? nodeId,
      focusHistory: nodeId == null
          ? state.focusHistory
          : [
              nodeId,
              ...state.focusHistory.where((id) => id != nodeId),
            ].take(32).toList(growable: false),
      expandedNodeIds: state.expandedNodeIds,
      favoriteNodeIds: state.favoriteNodeIds,
      masteredNodeIds: state.masteredNodeIds,
      cameraScale: state.cameraScale,
      cameraOffsetX: state.cameraOffsetX,
      cameraOffsetY: state.cameraOffsetY,
      onboardingCompleted: state.onboardingCompleted,
    );
    _dirty = true;
  }

  /// The last focused node, if it still exists in the graph.
  String? get focusedNodeId {
    final id = state.focusedNodeId;
    if (id == null) return null;
    return graph.nodeById(id) == null ? null : id;
  }

  // ── edits ────────────────────────────────────────────────

  /// Adds or updates a node. Returns the node actually stored (the store may
  /// have merged it with an existing alias twin — see [findDuplicateOf]).
  GraphNode putNode(GraphNode node) {
    graph.upsertNode(node, allowReplace: graph.nodeById(node.id) != null);
    _dirty = true;
    return node;
  }

  /// Adds an edge, first checking that an equivalent relation does not already
  /// exist under a different id (the graph throws in that case; we surface it
  /// as `false` so the UI can show a friendly duplicate message).
  bool tryPutEdge(GraphEdge edge) {
    if (graph.findRelation(edge.type, edge.sourceNodeId, edge.targetNodeId) !=
        null) {
      return false;
    }
    graph.upsertEdge(edge);
    _dirty = true;
    return true;
  }

  void removeNode(String id) {
    graph.removeNode(id);
    if (state.focusedNodeId == id) setFocusedNode(null);
    _dirty = true;
  }

  void removeEdge(String edgeId) {
    graph.removeEdge(edgeId);
    _dirty = true;
  }

  /// Marks the graph as changed after an in-place bulk edit that did not go
  /// through [putNode] / [tryPutEdge] — today that is [GraphMerger], which
  /// rewrites the live graph with `replaceWith` after validating a batch.
  void markChanged() {
    _dirty = true;
  }

  /// Persists only when something changed. Atomic write, cheap no-op otherwise.
  Future<void> saveIfDirty() async {
    if (!_dirty) return;
    final json = _encode(graph, state);
    if (json == _lastSaved) {
      _dirty = false;
      return;
    }
    await AtomicFile.writeString(_file, json);
    _lastSaved = json;
    _dirty = false;
  }
}

/// One user edit action against the graph. The service validates every change
/// against the live graph *before* applying it, so a failed edit never leaves
/// a half-written graph behind.
sealed class GraphEdit {
  const GraphEdit();
}

class AddNodeEdit extends GraphEdit {
  AddNodeEdit({required this.node});
  final GraphNode node;
}

class RemoveNodeEdit extends GraphEdit {
  RemoveNodeEdit({required this.nodeId});
  final String nodeId;
}

class AddEdgeEdit extends GraphEdit {
  AddEdgeEdit({required this.edge});
  final GraphEdge edge;
}

class RemoveEdgeEdit extends GraphEdit {
  RemoveEdgeEdit({required this.edgeId});
  final String edgeId;
}

class GraphEditResult {
  const GraphEditResult.success() : ok = true, error = null;
  const GraphEditResult.failure(this.error) : ok = false;

  final bool ok;
  final String? error;
}

/// Applies user edits to a [UserGraphStore], enforcing the SGline edge rules:
///
/// - both endpoints must exist;
/// - no self loops;
/// - no duplicate relations (same direction dependency, or either-direction
///   related);
/// - dependency direction is always 基础 → 后续 (the caller's responsibility,
///   but this service rejects an edge that reverses an existing dependency).
class GraphEditService {
  GraphEditService(this._store);

  final UserGraphStore _store;

  KnowledgeGraph get graph => _store.graph;

  Future<GraphEditResult> apply(GraphEdit edit) async {
    final failure = _validate(edit);
    if (failure != null) return GraphEditResult.failure(failure);
    switch (edit) {
      case AddNodeEdit(:final node):
        _store.putNode(node);
      case RemoveNodeEdit(:final nodeId):
        _store.removeNode(nodeId);
      case AddEdgeEdit(:final edge):
        if (!_store.tryPutEdge(edge)) {
          return const GraphEditResult.failure('duplicate-relation');
        }
      case RemoveEdgeEdit(:final edgeId):
        _store.removeEdge(edgeId);
    }
    await _store.saveIfDirty();
    return const GraphEditResult.success();
  }

  String? _validate(GraphEdit edit) {
    switch (edit) {
      case AddNodeEdit(:final node):
        if (node.id.trim().isEmpty) return 'empty-id';
        if (node.canonicalName.trim().isEmpty) return 'empty-name';
        if (node.type == NodeType.proposition) {
          if (node.assumptions.isEmpty || node.conclusions.isEmpty) {
            return 'proposition-needs-assumptions-and-conclusions';
          }
          if (node.formalContent.trim().isEmpty) {
            return 'proposition-needs-formal-statement';
          }
        }
        final twin = findDuplicateOf(node.canonicalName, node.type);
        if (twin != null && twin.id != node.id) {
          return 'duplicate-name:${twin.id}';
        }
      case RemoveNodeEdit(:final nodeId):
        if (graph.nodeById(nodeId) == null) return 'missing-node';
      case AddEdgeEdit(:final edge):
        if (graph.nodeById(edge.sourceNodeId) == null ||
            graph.nodeById(edge.targetNodeId) == null) {
          return 'missing-endpoint';
        }
        if (edge.sourceNodeId == edge.targetNodeId) return 'self-loop';
        if (edge.explanation.trim().isEmpty) return 'edge-needs-explanation';
        // 任务书 §5.3：V1 不创建命题 → 定义的有向依赖。
        if (edge.type == EdgeType.dependency &&
            graph.nodeById(edge.sourceNodeId)!.type == NodeType.proposition &&
            graph.nodeById(edge.targetNodeId)!.type == NodeType.definition) {
          return 'proposition-to-definition-dependency-forbidden';
        }
        final reversed = graph.findRelation(
          edge.type,
          edge.targetNodeId,
          edge.sourceNodeId,
        );
        if (edge.type == EdgeType.dependency && reversed != null) {
          return 'conflicts-with-existing-dependency';
        }
      case RemoveEdgeEdit(:final edgeId):
        if (graph.edges[edgeId] == null) return 'missing-edge';
    }
    return null;
  }

  /// Returns an existing node that [NameNormalizer] considers the same concept
  /// as [name] with the given [type], so the caller can reuse it instead of
  /// creating a near-duplicate. Same-name nodes of different types (or under a
  /// different context tag) are NOT duplicates.
  GraphNode? findDuplicateOf(String name, NodeType type) {
    final resolved = graph.resolve(name);
    if (resolved == null) return null;
    return resolved.type == type ? resolved : null;
  }

  /// Stable new node id: prefixed, timestamp+random, never derived from the
  /// display name (per the task spec §6).
  static String newNodeId(NodeType type) {
    final prefix = type == NodeType.definition ? 'udef' : 'uprop';
    final stamp = DateTime.now().microsecondsSinceEpoch.toRadixString(36);
    return '$prefix-$stamp-${_nextSerial()}';
  }

  static String newEdgeId() =>
      'ue-${DateTime.now().microsecondsSinceEpoch.toRadixString(36)}-'
      '${_nextSerial()}';

  static int _serial = 0;
  static int _nextSerial() {
    _serial = (_serial + 1) & 0xFFFFF;
    return _serial;
  }
}
