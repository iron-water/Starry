import 'dart:io';

import 'package:starry/features/knowledge/graph_sgline_service.dart';
import 'package:starry_domain/starry_domain.dart';

KnowledgeGraph? _seed;

/// Loads the real bundled seed from the app assets directory (the test working
/// directory is `app/`), so every study/graph test runs on the same
/// group-theory graph the device ships with. Call once in `setUpAll`.
Future<void> loadSeedIntoGraph() async {
  if (_seed != null) return;
  final raw = await File('assets/seed/group_theory_v1.json').readAsString();
  _seed = await loadSeedGraph(load: (_) => Future.value(raw));
}

/// A fresh mutable copy of the seed graph, for tests that edit it.
KnowledgeGraph buildSeedGraph() {
  final seed = _seed;
  if (seed == null) {
    throw StateError('call loadSeedIntoGraph() in setUpAll first');
  }
  return KnowledgeGraph.fromJson(seed.toJson());
}
