import 'dart:async';

import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:starry_domain/starry_domain.dart';

import '../../core/graph/graph_service.dart';
import '../../core/graph/user_graph_store.dart';
import '../settings/settings_controller.dart';
import 'graph_sgline_service.dart';

/// The user's mutable graph. First launch seeds from the bundled group-theory
/// graph; after that the JSON in `.starry/graph.json` (or legacy
/// `.sgline/graph.json`) is the source of truth.
final userGraphStoreProvider = FutureProvider<UserGraphStore>((ref) async {
  final vaultDir = await ref.watch(vaultDirectoryProvider.future);
  final store = await UserGraphStore.load(
    vaultDir.path,
    loadSeed: loadSeedGraph,
  );
  ref.onDispose(() {
    unawaited(store.saveIfDirty());
  });
  return store;
});

class GraphEditCounter extends Notifier<int> {
  @override
  int build() => 0;
  void bump() => state++;
}

final graphEditCounterProvider = NotifierProvider<GraphEditCounter, int>(
  GraphEditCounter.new,
);

final knowledgeGraphProvider = FutureProvider<KnowledgeGraph>((ref) async {
  ref.watch(graphEditCounterProvider);
  final store = await ref.watch(userGraphStoreProvider.future);
  return store.graph;
});

final graphSglineServiceProvider = FutureProvider<SglineService>((ref) async {
  final graph = await ref.watch(knowledgeGraphProvider.future);
  return GraphSglineService(graph);
});

final graphEditServiceProvider = FutureProvider<GraphEditService>((ref) async {
  final store = await ref.watch(userGraphStoreProvider.future);
  return GraphEditService(store);
});

final knowledgeGraphValueProvider = Provider<KnowledgeGraph?>((ref) {
  return ref.watch(knowledgeGraphProvider).value;
});

Future<GraphEditResult> applyGraphEdit(WidgetRef ref, GraphEdit edit) async {
  final service = await ref.read(graphEditServiceProvider.future);
  final result = await service.apply(edit);
  if (result.ok) {
    ref.read(graphEditCounterProvider.notifier).bump();
  }
  return result;
}
