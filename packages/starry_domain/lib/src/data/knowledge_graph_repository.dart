import 'graph_snapshot.dart';

/// Storage boundary used by the application layer.
/// Implementations may use SQLite, a file, or an in-memory test store.
abstract interface class KnowledgeGraphRepository {
  Future<GraphSnapshot?> load();

  Future<void> save(GraphSnapshot snapshot);

  Future<void> clear();
}

class InMemoryKnowledgeGraphRepository implements KnowledgeGraphRepository {
  GraphSnapshot? _snapshot;

  @override
  Future<GraphSnapshot?> load() async => _snapshot;

  @override
  Future<void> save(GraphSnapshot snapshot) async {
    _snapshot = GraphSnapshot.fromJson(snapshot.toJson());
  }

  @override
  Future<void> clear() async => _snapshot = null;
}
