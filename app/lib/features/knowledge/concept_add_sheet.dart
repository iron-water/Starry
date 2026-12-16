import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:starry_domain/starry_domain.dart';

import '../../l10n/app_localizations.dart';
import '../../core/graph/user_graph_store.dart';
import 'knowledge_providers.dart';

/// What relation the new concept should get to the current focus.
enum _RelationChoice { toFocus, fromFocus, related, none }

/// Adds a concept (definition or proposition) to the user's graph, optionally
/// connecting it to the currently focused node.
///
/// Per the product rules:
/// - nodes only ever enter through the user pressing save here (AI suggestions
///   land in this sheet as pre-filled fields, never straight into the graph);
/// - dependency is always 基础 → 后续; the default for definition↔proposition
///   and same-type pairs is related (~), an arrow must be chosen explicitly.
class ConceptAddSheet extends ConsumerStatefulWidget {
  const ConceptAddSheet({super.key, required this.focus});

  final GraphNode focus;

  static Future<void> show(
    BuildContext context,
    WidgetRef ref,
    GraphNode focus,
  ) {
    return showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder: (_) => ConceptAddSheet(focus: focus),
    );
  }

  @override
  ConsumerState<ConceptAddSheet> createState() => _ConceptAddSheetState();
}

class _ConceptAddSheetState extends ConsumerState<ConceptAddSheet> {
  final _name = TextEditingController();
  final _summary = TextEditingController();
  final _formal = TextEditingController();
  final _explanation = TextEditingController();
  final _assumptions = TextEditingController();
  final _conclusions = TextEditingController();
  final _aliases = TextEditingController();
  NodeType _type = NodeType.definition;
  _RelationChoice _relation = _RelationChoice.related;
  bool _saving = false;
  String? _message;

  @override
  void dispose() {
    _name.dispose();
    _summary.dispose();
    _formal.dispose();
    _explanation.dispose();
    _assumptions.dispose();
    _conclusions.dispose();
    _aliases.dispose();
    super.dispose();
  }

  bool get _isProposition => _type == NodeType.proposition;

  List<String> _lines(TextEditingController c) => [
    for (final line in c.text.split('\n'))
      if (line.trim().isNotEmpty) line.trim(),
  ];

  Future<void> _save() async {
    final l10n = AppLocalizations.of(context);
    final name = _name.text.trim();
    if (name.isEmpty || _saving) return;
    setState(() {
      _saving = true;
      _message = null;
    });

    // Reuse an existing concept when the name resolves to one of the same
    // type — never create a second "群"/"Group" twin.
    final editService = await ref.read(graphEditServiceProvider.future);
    final existing = editService.findDuplicateOf(name, _type);
    final GraphNode node;
    final bool reused;
    if (existing != null) {
      node = existing;
      reused = true;
    } else {
      reused = false;
      final now = DateTime.now().toUtc();
      final formal = _formal.text.trim();
      if (_isProposition && formal.isEmpty) {
        setState(() {
          _saving = false;
          _message = l10n.conceptError(l10n.conceptFormal);
        });
        return;
      }
      if (_relation != _RelationChoice.none &&
          _explanation.text.trim().isEmpty) {
        setState(() {
          _saving = false;
          _message = l10n.conceptError(l10n.conceptExplanation);
        });
        return;
      }
      node = GraphNode(
        id: GraphEditService.newNodeId(_type),
        type: _type,
        canonicalName: name,
        summary: _summary.text.trim(),
        formalContent: formal,
        aliases: _lines(_aliases),
        assumptions: _isProposition ? _lines(_assumptions) : const [],
        conclusions: _isProposition ? _lines(_conclusions) : const [],
        reviewStatus: ReviewStatus.userReviewed,
        createdAt: now,
        updatedAt: now,
      );
      final addResult = await applyGraphEdit(
        ref,
        AddNodeEdit(node: node),
      );
      if (!addResult.ok) {
        setState(() {
          _saving = false;
          _message = l10n.conceptError(addResult.error ?? '?');
        });
        return;
      }
    }

    // Connect to the focus node if requested. Focus → new means the new
    // concept is more advanced, so the dependency edge is focus → node.
    if (_relation != _RelationChoice.none && !reused) {
      final (source, target) = switch (_relation) {
        _RelationChoice.toFocus => (node.id, widget.focus.id),
        _RelationChoice.fromFocus => (widget.focus.id, node.id),
        _RelationChoice.related ||
        _RelationChoice.none => (widget.focus.id, node.id),
      };
      final type = _relation == _RelationChoice.related
          ? EdgeType.related
          : EdgeType.dependency;
      final edge = GraphEdge(
        id: GraphEditService.newEdgeId(),
        sourceNodeId: source,
        targetNodeId: target,
        type: type,
        explanation: _explanation.text.trim(),
        createdAt: DateTime.now().toUtc(),
      );
      final edgeResult = await applyGraphEdit(
        ref,
        AddEdgeEdit(edge: edge),
      );
      if (!edgeResult.ok && mounted) {
        // The node itself was added; report only the link failure.
        setState(() {
          _saving = false;
          _message = l10n.conceptError(edgeResult.error ?? '?');
        });
        await _finish(l10n, node, reused: false);
        return;
      }
    }

    if (!mounted) return;
    setState(() {
      _saving = false;
      _message = reused ? l10n.conceptDuplicate : null;
    });
    await _finish(l10n, node, reused: reused);
  }

  Future<void> _finish(
    AppLocalizations l10n,
    GraphNode node, {
    required bool reused,
  }) async {
    await ref
        .read(userGraphStoreProvider.future)
        .then((store) => store.setFocusedNode(node.id));
    if (!mounted) return;
    final messenger = ScaffoldMessenger.of(context);
    if (!reused && _message == null) {
      messenger.showSnackBar(
        SnackBar(content: Text(l10n.conceptSaved(node.name))),
      );
    } else if (_message != null) {
      messenger.showSnackBar(SnackBar(content: Text(_message!)));
    }
    Navigator.of(context).pop(node.id);
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    final scheme = Theme.of(context).colorScheme;

    return DraggableScrollableSheet(
      expand: false,
      initialChildSize: 0.85,
      maxChildSize: 0.95,
      builder: (context, scrollController) => Container(
        decoration: BoxDecoration(
          color: scheme.surface,
          borderRadius: const BorderRadius.vertical(top: Radius.circular(20)),
        ),
        child: Column(
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(20, 16, 20, 4),
              child: Row(
                children: [
                  Expanded(
                    child: Text(
                      l10n.addConcept,
                      style: Theme.of(context).textTheme.titleMedium,
                    ),
                  ),
                  IconButton(
                    icon: const Icon(Icons.close),
                    onPressed: () => Navigator.of(context).pop(),
                  ),
                ],
              ),
            ),
            Expanded(
              child: ListView(
                controller: scrollController,
                padding: const EdgeInsets.fromLTRB(20, 4, 20, 24),
                children: [
                  SegmentedButton<NodeType>(
                    segments: [
                      ButtonSegment(
                        value: NodeType.definition,
                        label: Text(l10n.definitionLabel),
                        icon: const Icon(Icons.square_outlined, size: 18),
                      ),
                      ButtonSegment(
                        value: NodeType.proposition,
                        label: Text(l10n.propositionLabel),
                        icon: const Icon(Icons.arrow_outward, size: 18),
                      ),
                    ],
                    selected: {_type},
                    onSelectionChanged: (selection) =>
                        setState(() => _type = selection.first),
                  ),
                  const SizedBox(height: 14),
                  TextField(
                    controller: _name,
                    decoration: InputDecoration(
                      labelText: l10n.conceptName,
                      border: const OutlineInputBorder(),
                    ),
                    textInputAction: TextInputAction.next,
                  ),
                  const SizedBox(height: 12),
                  TextField(
                    controller: _summary,
                    decoration: InputDecoration(
                      labelText: l10n.conceptSummary,
                      border: const OutlineInputBorder(),
                    ),
                    minLines: 1,
                    maxLines: 3,
                  ),
                  if (_isProposition) ...[
                    TextField(
                      controller: _formal,
                      decoration: InputDecoration(
                        labelText: l10n.conceptFormal,
                        border: const OutlineInputBorder(),
                      ),
                      minLines: 2,
                      maxLines: 5,
                    ),
                    const SizedBox(height: 12),
                    TextField(
                      controller: _assumptions,
                      decoration: InputDecoration(
                        labelText: l10n.conceptAssumptions,
                        border: const OutlineInputBorder(),
                      ),
                      minLines: 2,
                      maxLines: 5,
                    ),
                    const SizedBox(height: 12),
                    TextField(
                      controller: _conclusions,
                      decoration: InputDecoration(
                        labelText: l10n.conceptConclusions,
                        border: const OutlineInputBorder(),
                      ),
                      minLines: 2,
                      maxLines: 5,
                    ),
                  ],
                  if (_relation != _RelationChoice.none) ...[
                    const SizedBox(height: 12),
                    TextField(
                      controller: _explanation,
                      decoration: InputDecoration(
                        labelText: l10n.conceptExplanation,
                        border: const OutlineInputBorder(),
                      ),
                      minLines: 1,
                      maxLines: 3,
                    ),
                  ],
                  TextField(
                    controller: _aliases,
                    decoration: InputDecoration(
                      labelText: l10n.conceptAliases,
                      border: const OutlineInputBorder(),
                    ),
                    minLines: 1,
                    maxLines: 3,
                  ),
                  const SizedBox(height: 18),
                  Text(
                    l10n.addConceptConnectTo(widget.focus.name),
                    style: TextStyle(
                      fontSize: 12,
                      fontWeight: FontWeight.w600,
                      color: scheme.onSurfaceVariant,
                    ),
                  ),
                  const SizedBox(height: 2),
                  Text(
                    l10n.edgeDefaultNote,
                    style: TextStyle(
                      fontSize: 11,
                      color: scheme.onSurfaceVariant.withValues(alpha: 0.8),
                    ),
                  ),
                  RadioGroup<_RelationChoice>(
                    groupValue: _relation,
                    onChanged: (v) {
                      if (v != null) setState(() => _relation = v);
                    },
                    child: Column(
                      children: [
                        RadioListTile<_RelationChoice>(
                          value: _RelationChoice.toFocus,
                          title: Text(
                            l10n.edgeToFocus,
                            style: const TextStyle(fontSize: 13.5),
                          ),
                        ),
                        RadioListTile<_RelationChoice>(
                          value: _RelationChoice.fromFocus,
                          title: Text(
                            l10n.edgeFromFocus,
                            style: const TextStyle(fontSize: 13.5),
                          ),
                        ),
                        RadioListTile<_RelationChoice>(
                          value: _RelationChoice.related,
                          title: Text(
                            l10n.edgeRelated,
                            style: const TextStyle(fontSize: 13.5),
                          ),
                        ),
                        RadioListTile<_RelationChoice>(
                          value: _RelationChoice.none,
                          title: Text(
                            l10n.edgeNone,
                            style: const TextStyle(fontSize: 13.5),
                          ),
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(height: 8),
                  FilledButton.icon(
                    onPressed: _saving ? null : _save,
                    icon: _saving
                        ? const SizedBox(
                            width: 16,
                            height: 16,
                            child: CircularProgressIndicator(strokeWidth: 2),
                          )
                        : const Icon(Icons.add),
                    label: Text(l10n.addConcept),
                  ),
                ],
              ),
            ),
          ],
        ),
      ),
    );
  }
}
