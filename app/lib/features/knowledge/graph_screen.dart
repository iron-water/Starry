import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';
import 'package:starry_domain/starry_domain.dart';

import '../../core/graph_view/graph_layout.dart';
import '../../core/perf/perf_trace.dart';
import '../../core/study/study_index.dart';
import '../../core/study/study_model.dart';
import '../../core/vault/vault_index.dart';
import '../../l10n/app_localizations.dart';
import '../notes/note_library_controller.dart';
import '../notes/note_list_sheet.dart';
import '../notes/note_passage_sheet.dart';
import 'concept_add_sheet.dart';
import 'concept_sheet.dart';
import 'graph_canvas.dart';
import 'knowledge_providers.dart';
import 'note_graph_link.dart';
import 'note_jump.dart';
import 'perf_screen.dart';
import 'study_providers.dart';

/// The layout for the current graph, rebuilt only when the graph changes.
///
/// The layout is the expensive part of drawing a big graph, so it is computed
/// once per graph version and logged with its own `SG_PERF` line.
final graphLayoutProvider = FutureProvider<GraphLayout>((ref) async {
  final graph = await ref.watch(knowledgeGraphProvider.future);
  final trace = PerfTrace('graph-layout')..start();
  final layout = trace.sync(
    'layout',
    () => GraphLayout.compute(graph),
    detail: {'nodes': graph.nodeCount, 'edges': graph.edgeCount},
  );
  trace.finish();
  return layout;
});

/// Concept explorer: the focused concept in the middle, its prerequisites,
/// successors and related concepts around it — plus a whole-map view for the
/// full dependency structure.
class GraphScreen extends ConsumerStatefulWidget {
  const GraphScreen({super.key, this.focusId});

  final String? focusId;

  @override
  ConsumerState<GraphScreen> createState() => _GraphScreenState();
}

class _GraphScreenState extends ConsumerState<GraphScreen> {
  String? _focusId;
  bool _mapView = false;
  bool _building = false;
  final _canvasController = GraphCanvasController();

  @override
  void initState() {
    super.initState();
    // The canvas sets the focus request before this page exists, so a listener
    // alone never sees it; consume whatever is pending once we are mounted.
    WidgetsBinding.instance.addPostFrameCallback((_) => _consumeFocusRequest());
  }

  /// Handles a concept chip tap coming from the note canvas: focus that node
  /// and show it on the whole map, where its place in the structure is visible.
  void _consumeFocusRequest() {
    if (!mounted) return;
    final request = ref.read(graphFocusProvider);
    if (request == null) return;
    ref.read(graphFocusProvider.notifier).clear();
    setState(() {
      _focusId = request.conceptId;
      _mapView = true;
    });
  }

  String _resolveFocus(KnowledgeGraph graph) {
    final requested = _focusId ?? widget.focusId;
    if (requested != null) {
      final byId = graph.nodeById(requested) ?? graph.resolve(requested);
      if (byId != null) return byId.id;
    }
    // Restore the last focused node from the persistent graph state before
    // falling back to the seed default ("群").
    final store = ref.read(userGraphStoreProvider).value;
    final remembered = store?.focusedNodeId;
    if (remembered != null && graph.nodeById(remembered) != null) {
      return remembered;
    }
    final group = graph.resolve('群');
    if (group != null) return group.id;
    return graph.nodes.keys.first;
  }

  void _rememberFocus(String id) {
    _focusId = id;
    final store = ref.read(userGraphStoreProvider).value;
    if (store != null && store.state.focusedNodeId != id) {
      store.setFocusedNode(id);
      store.saveIfDirty();
    }
  }

  Future<void> _addConcept() async {
    final graph = ref.read(knowledgeGraphProvider).value;
    if (graph == null) return;
    final focus = graph.nodeById(_resolveFocus(graph));
    if (focus == null) return;
    await ConceptAddSheet.show(context, ref, focus);
  }

  /// Builds the graph from every note discovered in the open-note vault.
  Future<void> _buildFromNotes() async {
    final l10n = AppLocalizations.of(context);
    setState(() => _building = true);
    try {
      final docs = await ref.read(libraryProvider.notifier).readAllNotes();
      final report = await ref
          .read(studyGraphServiceProvider)
          .buildFromAll(docs);
      if (!mounted) return;
      final messenger = ScaffoldMessenger.of(context);
      messenger.showSnackBar(
        SnackBar(
          content: Text(
            report.hasErrors
                ? l10n.studyBuildFailed(report.issues.join('; '))
                : report.alreadyPresent
                ? l10n.studyBuildNothing(report.nodeCount, report.edgeCount)
                : l10n.studyBuildDone(
                    report.addedNodes,
                    report.addedEdges,
                    report.reusedNodes,
                    report.skippedEdges,
                  ),
          ),
          duration: const Duration(seconds: 6),
        ),
      );
      ref.invalidate(graphLayoutProvider);
    } finally {
      if (mounted) setState(() => _building = false);
    }
  }

  Future<void> _openNotePath(
    String notePath, {
    String? highlightBlockId,
  }) async {
    final doc = await ref.read(libraryProvider.notifier).readNote(notePath);
    if (doc == null || !mounted) return;
    await NotePassageSheet.show(
      context,
      doc: doc,
      highlightBlockId: highlightBlockId,
      onEditConcepts: (linked) async {
        List<String>? updated;
        await ConceptSheet.show(
          context,
          linkedIds: linked,
          onChanged: (ids) => updated = ids,
        );
        if (updated != null) {
          await ref
              .read(libraryProvider.notifier)
              .setNoteConcepts(notePath, updated!);
        }
        return updated;
      },
    );
  }

  Future<void> _openNotesList() async {
    await NoteVaultSheet.show(
      context,
      onOpenNote: (NoteSummary summary) => _openNotePath(summary.relativePath),
      onBuildAll: _buildFromNotes,
    );
  }

  /// Opens the note paragraph that taught [conceptId] right inside Starry.
  Future<void> _jumpToStudyRef(StudyRef ref_, String conceptId) async {
    ref.read(noteJumpProvider.notifier).jumpTo(
      notePath: ref_.notePath,
      blockId: ref_.blockId,
      conceptId: conceptId,
    );
    await _openNotePath(ref_.notePath, highlightBlockId: ref_.blockId);
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    // A concept chip in the canvas asked for this node: focus it, and switch to
    // the map so the concept is seen in context rather than alone.
    ref.listen(graphFocusProvider, (previous, next) {
      if (next == null) return;
      _consumeFocusRequest();
    });
    final graphAsync = ref.watch(knowledgeGraphProvider);
    return Scaffold(
      appBar: AppBar(
        automaticallyImplyLeading: false,
        title: Text(l10n.graphTitle),
        actions: [
          SegmentedButton<bool>(
            showSelectedIcon: false,
            style: const ButtonStyle(
              visualDensity: VisualDensity.compact,
              tapTargetSize: MaterialTapTargetSize.shrinkWrap,
            ),
            segments: [
              ButtonSegment(value: false, label: Text(l10n.graphNeighborhood)),
              ButtonSegment(value: true, label: Text(l10n.graphMap)),
            ],
            selected: {_mapView},
            onSelectionChanged: (selection) {
              setState(() => _mapView = selection.first);
            },
          ),
          const SizedBox(width: 8),
          if (_building)
            const Padding(
              padding: EdgeInsets.symmetric(horizontal: 12),
              child: Center(
                child: SizedBox(
                  width: 18,
                  height: 18,
                  child: CircularProgressIndicator(strokeWidth: 2),
                ),
              ),
            )
          else
            IconButton(
              tooltip: l10n.studyBuildGraph,
              icon: const Icon(Icons.auto_awesome),
              onPressed: _buildFromNotes,
            ),
          IconButton(
            tooltip: l10n.notesTitle,
            icon: const Icon(Icons.collections_bookmark_outlined),
            onPressed: _openNotesList,
          ),
          IconButton(
            tooltip: l10n.addConcept,
            icon: const Icon(Icons.add),
            onPressed: _addConcept,
          ),
          IconButton(
            tooltip: l10n.perfTitle,
            icon: const Icon(Icons.speed),
            onPressed: () => Navigator.of(context).push(
              MaterialPageRoute<void>(
                builder: (_) => const GraphPerfScreen(),
              ),
            ),
          ),
          IconButton(
            tooltip: l10n.settings,
            icon: const Icon(Icons.tune_rounded),
            onPressed: () => context.push('/settings'),
          ),
        ],
      ),
      body: graphAsync.when(
        loading: () => const Center(child: CircularProgressIndicator()),
        error: (error, _) => Center(
          child: Padding(
            padding: const EdgeInsets.all(32),
            child: Text(
              l10n.knowledgeUnavailable('$error'),
              textAlign: TextAlign.center,
            ),
          ),
        ),
        data: (graph) {
          if (graph.nodeCount == 0) {
            return Center(child: Text(l10n.knowledgeUnavailable('')));
          }
          final focusId = _resolveFocus(graph);
          final focus = graph.nodeById(focusId)!;
          // Keep the persistent state in sync with what the user is looking
          // at, so re-entering the page restores this focus. Scheduled
          // post-frame so we never write during build.
          WidgetsBinding.instance.addPostFrameCallback((_) {
            if (mounted) _rememberFocus(focusId);
          });
          if (_mapView) {
            final layoutAsync = ref.watch(graphLayoutProvider);
            return Column(
              children: [
                Expanded(
                  child: layoutAsync.when(
                    loading: () =>
                        const Center(child: CircularProgressIndicator()),
                    error: (error, _) => Center(child: Text('$error')),
                    data: (layout) => Stack(
                      children: [
                        Positioned.fill(
                          child: GraphCanvas(
                            layout: layout,
                            controller: _canvasController,
                            focusId: focusId,
                            onSelect: (id) => setState(() => _focusId = id),
                          ),
                        ),
                        Positioned(
                          left: 12,
                          bottom: 12,
                          child: _MapLegend(
                            nodes: layout.nodeCount,
                            edges: layout.edgeCount,
                            layers: layout.layerCount,
                            hint: l10n.graphMapHint,
                          ),
                        ),
                        Positioned(
                          right: 12,
                          bottom: 12,
                          child: Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              _MapButton(
                                icon: Icons.add,
                                tooltip: l10n.graphZoomIn,
                                onTap: () => _canvasController.zoomBy(1.25),
                              ),
                              const SizedBox(height: 8),
                              _MapButton(
                                icon: Icons.remove,
                                tooltip: l10n.graphZoomOut,
                                onTap: () => _canvasController.zoomBy(0.8),
                              ),
                              const SizedBox(height: 8),
                              _MapButton(
                                icon: Icons.center_focus_strong,
                                tooltip: l10n.graphCenterOnFocus,
                                onTap: () =>
                                    _canvasController.focusOn(focusId),
                              ),
                            ],
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
                _ConceptDetails(
                  node: focus,
                  neighborhood: graph.neighborhoodOf(focusId),
                  onSelect: (id) => setState(() => _focusId = id),
                  onOpenStudyRef: _jumpToStudyRef,
                  onOpenNote: (path) => _openNotePath(path),
                ),
              ],
            );
          }
          final neighborhood = graph.neighborhoodOf(focusId);
          return Column(
            children: [
              Expanded(
                child: _NeighborhoodCanvas(
                  focus: focus,
                  neighborhood: neighborhood,
                  onSelect: (id) => setState(() => _focusId = id),
                ),
              ),
              _ConceptDetails(
                node: focus,
                neighborhood: neighborhood,
                onSelect: (id) => setState(() => _focusId = id),
                onOpenStudyRef: _jumpToStudyRef,
                onOpenNote: (path) => _openNotePath(path),
              ),
            ],
          );
        },
      ),
    );
  }
}

class _MapLegend extends StatelessWidget {
  const _MapLegend({
    required this.nodes,
    required this.edges,
    required this.layers,
    required this.hint,
  });

  final int nodes;
  final int edges;
  final int layers;
  final String hint;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
      decoration: BoxDecoration(
        color: scheme.surface.withValues(alpha: 0.86),
        borderRadius: BorderRadius.circular(12),
        border: Border.all(color: scheme.outlineVariant),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        mainAxisSize: MainAxisSize.min,
        children: [
          Text(
            '$nodes · $edges · $layers',
            style: TextStyle(
              fontSize: 12,
              fontWeight: FontWeight.w700,
              color: scheme.onSurface,
            ),
          ),
          const SizedBox(height: 2),
          Text(
            hint,
            style: TextStyle(fontSize: 11, color: scheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }
}

class _MapButton extends StatelessWidget {
  const _MapButton({
    required this.icon,
    required this.tooltip,
    required this.onTap,
  });

  final IconData icon;
  final String tooltip;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Tooltip(
      message: tooltip,
      child: Material(
        color: scheme.surface.withValues(alpha: 0.9),
        elevation: 2,
        borderRadius: BorderRadius.circular(12),
        child: InkWell(
          borderRadius: BorderRadius.circular(12),
          onTap: onTap,
          child: SizedBox(
            width: 44,
            height: 44,
            child: Icon(icon, size: 20, color: scheme.onSurfaceVariant),
          ),
        ),
      ),
    );
  }
}

class _NeighborhoodCanvas extends StatelessWidget {
  const _NeighborhoodCanvas({
    required this.focus,
    required this.neighborhood,
    required this.onSelect,
  });

  final GraphNode focus;
  final NodeNeighborhood neighborhood;
  final ValueChanged<String> onSelect;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return LayoutBuilder(
      builder: (context, constraints) {
        if (constraints.maxWidth < 40 || constraints.maxHeight < 40) {
          return const SizedBox.shrink();
        }
        final center = Offset(
          constraints.maxWidth / 2,
          constraints.maxHeight * 0.46,
        );
        final positions = <String, Offset>{focus.id: center};
        // Side chips are laid out vertically; cap them so a hub concept with
        // a dozen successors does not turn into an unreadable pile. The
        // details panel below still lists every relation.
        const maxPerSide = 6;
        final prerequisites = neighborhood.prerequisites
            .take(maxPerSide)
            .toList();
        final successors = neighborhood.successors.take(maxPerSide).toList();
        final related = neighborhood.related.take(maxPerSide).toList();

        void place(List<GraphNode> nodes, Offset anchor, double spread) {
          for (var i = 0; i < nodes.length; i++) {
            final t = nodes.length == 1 ? 0.5 : i / (nodes.length - 1);
            positions[nodes[i].id] = anchor + Offset(0, (t - 0.5) * spread);
          }
        }

        final sideSpread = math.min(
          constraints.maxHeight * 0.66,
          (maxPerSide - 1) * 66.0,
        );
        place(
          prerequisites,
          center + Offset(-constraints.maxWidth * 0.30, 0),
          sideSpread,
        );
        place(
          successors,
          center + Offset(constraints.maxWidth * 0.30, 0),
          sideSpread,
        );
        place(
          related,
          Offset(
            center.dx,
            math.min(
              constraints.maxHeight - 40,
              center.dy + constraints.maxHeight * 0.30,
            ),
          ),
          constraints.maxWidth * 0.35,
        );
        // Spread related horizontally instead of vertically.
        for (var i = 0; i < related.length; i++) {
          final t = related.length == 1 ? 0.5 : i / (related.length - 1);
          positions[related[i].id] = Offset(
            center.dx + (t - 0.5) * constraints.maxWidth * 0.6,
            math.min(
              constraints.maxHeight - 36,
              center.dy + constraints.maxHeight * 0.32,
            ),
          );
        }

        final nodes = <String, GraphNode>{focus.id: focus};
        for (final n in [...prerequisites, ...successors, ...related]) {
          nodes[n.id] = n;
        }

        return GestureDetector(
          onTap: () {},
          child: Stack(
            children: [
              Positioned.fill(
                child: CustomPaint(
                  painter: _EdgePainter(
                    center: center,
                    positions: positions,
                    focusId: focus.id,
                    color: scheme.primary.withValues(alpha: 0.35),
                    relatedColor: scheme.outline.withValues(alpha: 0.4),
                  ),
                ),
              ),
              for (final entry in nodes.entries)
                Positioned(
                  left: positions[entry.key]!.dx - 74,
                  top: positions[entry.key]!.dy - 20,
                  width: 148,
                  child: _ConceptChip(
                    node: entry.value,
                    focused: entry.key == focus.id,
                    onTap: () => onSelect(entry.key),
                  ),
                ),
            ],
          ),
        );
      },
    );
  }
}

class _EdgePainter extends CustomPainter {
  _EdgePainter({
    required this.center,
    required this.positions,
    required this.focusId,
    required this.color,
    required this.relatedColor,
  });

  final Offset center;
  final Map<String, Offset> positions;
  final String focusId;
  final Color color;
  final Color relatedColor;

  @override
  void paint(Canvas canvas, Size size) {
    final paint = Paint()
      ..style = PaintingStyle.stroke
      ..strokeWidth = 1.2
      ..color = color;
    for (final entry in positions.entries) {
      if (entry.key == focusId) continue;
      final path = Path()
        ..moveTo(center.dx, center.dy)
        ..quadraticBezierTo(
          (center.dx + entry.value.dx) / 2,
          (center.dy + entry.value.dy) / 2 - 12,
          entry.value.dx,
          entry.value.dy,
        );
      canvas.drawPath(path, paint);
    }
  }

  @override
  bool shouldRepaint(_EdgePainter old) =>
      old.positions != positions ||
      old.color != color ||
      old.focusId != focusId;
}

class _ConceptChip extends StatelessWidget {
  const _ConceptChip({
    required this.node,
    required this.focused,
    required this.onTap,
  });

  final GraphNode node;
  final bool focused;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final isDefinition = node.type == NodeType.definition;
    final accent = isDefinition ? scheme.secondary : scheme.primary;
    return Material(
      color: focused
          ? accent
          : scheme.surfaceContainerHighest.withValues(alpha: 0.9),
      elevation: focused ? 2 : 0,
      borderRadius: BorderRadius.circular(focused ? 12 : 10),
      child: InkWell(
        borderRadius: BorderRadius.circular(focused ? 12 : 10),
        onTap: onTap,
        child: Container(
          padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
          decoration: BoxDecoration(
            borderRadius: BorderRadius.circular(focused ? 12 : 10),
            border: Border.all(
              color: focused ? accent : accent.withValues(alpha: 0.35),
              width: focused ? 0 : 0.8,
            ),
          ),
          child: Text(
            node.name,
            textAlign: TextAlign.center,
            maxLines: focused ? 2 : 1,
            overflow: TextOverflow.ellipsis,
            style: TextStyle(
              fontSize: focused ? 14 : 12.5,
              fontWeight: focused ? FontWeight.w700 : FontWeight.w500,
              color: focused ? scheme.onPrimary : scheme.onSurface,
            ),
          ),
        ),
      ),
    );
  }
}

class _ConceptDetails extends ConsumerWidget {
  const _ConceptDetails({
    required this.node,
    required this.neighborhood,
    required this.onSelect,
    required this.onOpenStudyRef,
    required this.onOpenNote,
  });

  final GraphNode node;
  final NodeNeighborhood neighborhood;
  final ValueChanged<String> onSelect;
  final Future<void> Function(StudyRef ref_, String conceptId) onOpenStudyRef;
  final Future<void> Function(String notePath) onOpenNote;

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final l10n = AppLocalizations.of(context);
    final scheme = Theme.of(context).colorScheme;
    final notes = ref.watch(libraryProvider).value?.summaries ?? const [];
    final links = NoteGraphLinkIndex(notes);
    final backlinks = links.notesFor(node.id);
    final graph = ref.read(knowledgeGraphProvider).value;
    final missingPrerequisites = graph == null
        ? const <GraphNode>[]
        : links.missingPrerequisites(graph, node.id);
    final studyRefs =
        ref.watch(studyIndexProvider).value?.refsFor(node.id) ??
        const <StudyRef>[];

    return Container(
      constraints: const BoxConstraints(maxHeight: 320),
      decoration: BoxDecoration(
        color: scheme.surface,
        border: Border(top: BorderSide(color: scheme.outlineVariant)),
      ),
      child: SingleChildScrollView(
        padding: const EdgeInsets.fromLTRB(20, 14, 76, 20),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Text(
                  node.type == NodeType.definition
                      ? l10n.definitionLabel
                      : l10n.propositionLabel,
                  style: TextStyle(
                    fontSize: 11,
                    fontWeight: FontWeight.w700,
                    letterSpacing: 0.4,
                    color: node.type == NodeType.definition
                        ? scheme.secondary
                        : scheme.primary,
                  ),
                ),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    node.name,
                    style: Theme.of(context).textTheme.titleMedium,
                  ),
                ),
              ],
            ),
            if (node.summary.isNotEmpty) ...[
              const SizedBox(height: 8),
              Text(
                node.summary,
                style: TextStyle(color: scheme.onSurfaceVariant, height: 1.5),
              ),
            ],
            if (neighborhood.prerequisites.isNotEmpty)
              _RelationRow(
                label: l10n.prerequisites,
                nodes: neighborhood.prerequisites,
                onSelect: onSelect,
              ),
            if (neighborhood.successors.isNotEmpty)
              _RelationRow(
                label: l10n.successors,
                nodes: neighborhood.successors,
                onSelect: onSelect,
              ),
            if (neighborhood.related.isNotEmpty)
              _RelationRow(
                label: l10n.related,
                nodes: neighborhood.related,
                onSelect: onSelect,
              ),
            if (missingPrerequisites.isNotEmpty) ...[
              const SizedBox(height: 12),
              Text(
                'Not covered by linked notes',
                style: TextStyle(
                  fontSize: 11.5,
                  fontWeight: FontWeight.w600,
                  color: scheme.tertiary,
                ),
              ),
              const SizedBox(height: 4),
              Wrap(
                spacing: 6,
                runSpacing: 6,
                children: [
                  for (final prerequisite in missingPrerequisites)
                    ActionChip(
                      label: Text(prerequisite.name),
                      onPressed: () => onSelect(prerequisite.id),
                    ),
                ],
              ),
            ],
            const SizedBox(height: 12),
            Text(
              l10n.studyRefsTitle,
              style: TextStyle(
                fontSize: 11.5,
                fontWeight: FontWeight.w600,
                color: scheme.onSurfaceVariant,
              ),
            ),
            const SizedBox(height: 4),
            if (studyRefs.isEmpty)
              Text(
                l10n.studyRefsEmpty,
                style: TextStyle(
                  fontSize: 12.5,
                  color: scheme.onSurfaceVariant,
                ),
              )
            else
              Wrap(
                spacing: 6,
                runSpacing: 6,
                children: [
                  for (final studyRef in studyRefs.take(8))
                    ActionChip(
                      avatar: Icon(
                        _stepIcon(studyRef.step),
                        size: 15,
                        color: scheme.primary,
                      ),
                      label: Text(
                        '${studyRef.step.labelZh} · ${studyRef.noteTitle}',
                      ),
                      tooltip: studyRef.excerpt,
                      onPressed: () => onOpenStudyRef(studyRef, node.id),
                    ),
                ],
              ),
            const SizedBox(height: 12),
            Text(
              l10n.backlinks,
              style: TextStyle(
                fontSize: 11.5,
                fontWeight: FontWeight.w600,
                color: scheme.onSurfaceVariant,
              ),
            ),
            const SizedBox(height: 4),
            if (backlinks.isEmpty)
              Text(
                l10n.noBacklinks,
                style: TextStyle(
                  fontSize: 12.5,
                  color: scheme.onSurfaceVariant,
                ),
              )
            else
              Wrap(
                spacing: 6,
                runSpacing: 6,
                children: [
                  for (final note in backlinks)
                    ActionChip(
                      label: Text(note.title),
                      onPressed: () => onOpenNote(note.relativePath),
                    ),
                ],
              ),
          ],
        ),
      ),
    );
  }

  static IconData _stepIcon(StudyStepKind step) => switch (step) {
    StudyStepKind.note => Icons.edit_note,
    StudyStepKind.example => Icons.lightbulb_outline,
    StudyStepKind.selfTest => Icons.quiz_outlined,
    StudyStepKind.review => Icons.fact_check_outlined,
  };
}

class _RelationRow extends StatelessWidget {
  const _RelationRow({
    required this.label,
    required this.nodes,
    required this.onSelect,
  });

  final String label;
  final List<GraphNode> nodes;
  final ValueChanged<String> onSelect;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Padding(
      padding: const EdgeInsets.only(top: 10),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(
            width: 84,
            child: Padding(
              padding: const EdgeInsets.only(top: 6),
              child: Text(
                label,
                style: TextStyle(
                  fontSize: 11.5,
                  fontWeight: FontWeight.w600,
                  color: scheme.onSurfaceVariant,
                ),
              ),
            ),
          ),
          Expanded(
            child: Wrap(
              spacing: 6,
              runSpacing: 6,
              children: [
                for (final node in nodes)
                  ActionChip(
                    label: Text(node.name),
                    onPressed: () => onSelect(node.id),
                  ),
              ],
            ),
          ),
        ],
      ),
    );
  }
}
