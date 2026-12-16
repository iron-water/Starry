/// SGline's knowledge-graph domain, usable from any Dart or Flutter app.
///
/// Extracted from `C:\Projects\SGline` (domain + seed parsing + snapshots only;
/// all UI and plugin-backed repositories stay in their host applications).
library;

export 'src/data/graph_snapshot.dart';
export 'src/data/knowledge_graph_repository.dart';
export 'src/data/seed_loader.dart';
export 'src/expansion/graph_merge.dart';
export 'src/graph/edge.dart';
export 'src/graph/graph.dart';
export 'src/graph/node.dart';
export 'src/graph/normalization/deduplicator.dart';
export 'src/graph/normalization/name_normalizer.dart';
export 'src/graph/traversal.dart';
export 'src/graph/validation/graph_validator.dart';
