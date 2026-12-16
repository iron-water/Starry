/// A concept in the math knowledge graph (SGline).
class ConceptSummary {
  const ConceptSummary({
    required this.id,
    required this.name,
    required this.type,
    this.summary = '',
    this.aliases = const [],
  });

  final String id;
  final String name;

  /// `definition` or `proposition`.
  final String type;
  final String summary;
  final List<String> aliases;
}

class ConceptNeighborhood {
  const ConceptNeighborhood({
    required this.concept,
    this.prerequisites = const [],
    this.successors = const [],
    this.related = const [],
  });

  final ConceptSummary concept;
  final List<ConceptSummary> prerequisites;
  final List<ConceptSummary> successors;
  final List<ConceptSummary> related;
}

/// Integration seam for SGline.
///
/// v1 ships [NullSglineService]: notes can *record* concept ids in frontmatter
/// and blocks, but nothing is resolved until the graph package is wired in.
/// Keeping this interface in `lib/core` means the graph implementation can be a
/// pure-Dart package with no changes to the note model.
abstract interface class SglineService {
  bool get isAvailable;

  Future<List<ConceptSummary>> search(String query, {int limit = 8});

  Future<ConceptNeighborhood?> neighborhood(String conceptId);

  Future<ConceptSummary?> resolve(String nameOrId);
}

class NullSglineService implements SglineService {
  const NullSglineService();

  @override
  bool get isAvailable => false;

  @override
  Future<ConceptNeighborhood?> neighborhood(String conceptId) async => null;

  @override
  Future<ConceptSummary?> resolve(String nameOrId) async => null;

  @override
  Future<List<ConceptSummary>> search(String query, {int limit = 8}) async =>
      const [];
}

/// Canonical form of concept ids stored on a note: trimmed, de-duplicated and
/// sorted, so the same set always serialises to the same frontmatter line.
List<String> normalizeConceptIds(Iterable<String> ids) {
  final unique = <String>{
    for (final id in ids)
      if (id.trim().isNotEmpty) id.trim(),
  };
  return unique.toList()..sort();
}
