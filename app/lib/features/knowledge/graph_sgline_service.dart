import 'package:flutter/services.dart' show rootBundle;
import 'package:starry_domain/starry_domain.dart';

import '../../core/graph/graph_service.dart';

/// Loads Starry's bundled group-theory seed graph.
Future<KnowledgeGraph> loadSeedGraph({
  Future<String> Function(String)? load,
}) async {
  final read = load ?? rootBundle.loadString;
  final loader = SeedLoader(loadAssetText: read);
  return loader.loadGroupTheory();
}

/// [SglineService] backed by the real knowledge graph.
class GraphSglineService implements SglineService {
  GraphSglineService(this.graph);

  final KnowledgeGraph graph;

  @override
  bool get isAvailable => graph.nodeCount > 0;

  @override
  Future<List<ConceptSummary>> search(String query, {int limit = 8}) async => [
    for (final node in graph.search(query, limit: limit)) _summary(node),
  ];

  @override
  Future<ConceptSummary?> resolve(String nameOrId) async {
    final node = graph.resolve(nameOrId);
    return node == null ? null : _summary(node);
  }

  @override
  Future<ConceptNeighborhood?> neighborhood(String conceptId) async {
    final node = graph.nodeById(conceptId);
    if (node == null) return null;
    final around = graph.neighborhoodOf(conceptId);
    return ConceptNeighborhood(
      concept: _summary(node),
      prerequisites: [for (final n in around.prerequisites) _summary(n)],
      successors: [for (final n in around.successors) _summary(n)],
      related: [for (final n in around.related) _summary(n)],
    );
  }

  static ConceptSummary _summary(GraphNode node) => ConceptSummary(
    id: node.id,
    name: node.name,
    type: node.type.name,
    summary: node.summary,
    aliases: node.aliases,
  );
}
