import 'package:starry_domain/starry_domain.dart';

import '../../core/vault/vault_index.dart';

class NoteGraphLinkIndex {
  const NoteGraphLinkIndex(this.notes);

  final List<NoteSummary> notes;

  List<NoteSummary> notesFor(String conceptId) => [
    for (final note in notes)
      if (note.sglineConcepts.contains(conceptId)) note,
  ];

  Set<String> linkedConceptIds() => {
    for (final note in notes) ...note.sglineConcepts,
  };

  List<GraphNode> missingPrerequisites(KnowledgeGraph graph, String conceptId) {
    final linked = linkedConceptIds();
    final neighborhood = graph.neighborhoodOf(conceptId);
    return [
      for (final node in neighborhood.prerequisites)
        if (!linked.contains(node.id)) node,
    ];
  }
}
