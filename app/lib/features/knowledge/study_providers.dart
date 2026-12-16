import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../core/model/note.dart';
import '../../core/perf/perf_trace.dart';
import '../../core/study/study_graph_builder.dart';
import '../../core/study/study_index.dart';
import '../settings/settings_controller.dart';
import 'knowledge_providers.dart';

final studyIndexProvider = FutureProvider<StudyIndex?>((ref) async {
  final vault = await ref.watch(vaultProvider.future);
  if (vault == null) return null;
  return StudyIndex.load(vault.root.path);
});

class StudyBuildReport {
  const StudyBuildReport({
    required this.addedNodes,
    required this.reusedNodes,
    required this.addedEdges,
    required this.skippedEdges,
    required this.steps,
    required this.concepts,
    required this.hasErrors,
    required this.issues,
    required this.traceLine,
    required this.nodeCount,
    required this.edgeCount,
    required this.alreadyPresent,
  });

  final int addedNodes;
  final int reusedNodes;
  final int addedEdges;
  final int skippedEdges;
  final int steps;
  final int concepts;
  final bool hasErrors;
  final List<String> issues;
  final String traceLine;
  final int nodeCount;
  final int edgeCount;
  final bool alreadyPresent;
}

class StudyGraphService {
  StudyGraphService(this._ref);

  final Ref _ref;

  Future<StudyBuildReport> buildFrom(NoteDoc doc) => buildFromAll([doc]);

  Future<StudyBuildReport> buildFromAll(List<NoteDoc> docs) async {
    final trace = PerfTrace('study-build')..start();
    final store = await _ref.read(userGraphStoreProvider.future);
    final index = await _ref.read(studyIndexProvider.future);
    final beforeNodes = store.graph.nodeCount;
    final beforeEdges = store.graph.edgeCount;

    var addedNodes = 0;
    var reusedNodes = 0;
    var addedEdges = 0;
    var skippedEdges = 0;
    var totalSteps = 0;
    final allConcepts = <String>{};
    final issues = <String>[];
    var hasErrors = false;

    for (final doc in docs) {
      final result = await trace.phase(
        'extract+merge',
        () async => StudyGraphBuilder(store.graph).build(doc),
        detail: {'blocks': doc.blocks.length},
      );
      addedNodes += result.merge.addedNodes.length;
      reusedNodes += result.merge.reusedNodes.length;
      addedEdges += result.merge.addedEdges.length;
      skippedEdges += result.merge.skippedEdges.length;
      totalSteps += result.steps.length;
      allConcepts.addAll(result.allConceptIds);
      if (result.merge.hasErrors) {
        hasErrors = true;
        for (final issue in result.merge.issues) {
          issues.add('${issue.severity.name}:${issue.code} ${issue.message}');
        }
      } else if (index != null) {
        index.upsertNote(
          doc.relativePath ?? '',
          doc.title,
          StudyIndex.entriesFrom(doc),
        );
      }
    }

    if (!hasErrors && (addedNodes > 0 || addedEdges > 0)) {
      store.markChanged();
      await trace.phase('save-graph', () => store.saveIfDirty());
    }
    if (index != null && index.isDirty) {
      await trace.phase('index', () => index.saveIfDirty());
    }
    if (!hasErrors) {
      _ref.read(graphEditCounterProvider.notifier).bump();
    }
    _ref.invalidate(studyIndexProvider);

    final line = trace.finish(
      detail: {
        'nodes': '$beforeNodes->${store.graph.nodeCount}',
        'edges': '$beforeEdges->${store.graph.edgeCount}',
        'steps': totalSteps,
      },
    );
    return StudyBuildReport(
      addedNodes: addedNodes,
      reusedNodes: reusedNodes,
      addedEdges: addedEdges,
      skippedEdges: skippedEdges,
      steps: totalSteps,
      concepts: allConcepts.length,
      hasErrors: hasErrors,
      issues: issues,
      traceLine: line,
      nodeCount: store.graph.nodeCount,
      edgeCount: store.graph.edgeCount,
      alreadyPresent: addedNodes == 0 && addedEdges == 0,
    );
  }
}

final studyGraphServiceProvider = Provider<StudyGraphService>(
  StudyGraphService.new,
);
