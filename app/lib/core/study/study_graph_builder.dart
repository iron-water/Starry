import 'package:starry_domain/starry_domain.dart';

import '../model/block.dart';
import '../model/note.dart';
import 'study_model.dart';

/// One study step after concept extraction: where it came from and which
/// concepts it talks about.
class StepLink {
  const StepLink({
    required this.step,
    required this.blockIds,
    required this.conceptIds,
    required this.newConceptIds,
    required this.text,
  });

  final StudyStep step;
  final List<String> blockIds;

  /// Every concept id this step mentions, existing or freshly created, sorted.
  final List<String> conceptIds;

  /// The subset of [conceptIds] created by this run.
  final List<String> newConceptIds;
  final String text;
}

/// Outcome of turning a note's study material into graph content.
class StudyGraphResult {
  const StudyGraphResult({
    required this.merge,
    required this.steps,
    required this.blockConcepts,
    required this.extractMicros,
  });

  final MergeResult merge;
  final List<StepLink> steps;

  /// `blockId -> concept ids`, ready to be written onto the blocks so the
  /// canvas can show concept chips and jump to the graph.
  final Map<String, List<String>> blockConcepts;

  /// Time spent matching concepts and assembling candidates (not the merge).
  final int extractMicros;

  Set<String> get allConceptIds => {
    for (final step in steps) ...step.conceptIds,
  };

  bool get changedNothing =>
      merge.addedNodes.isEmpty &&
      merge.addedEdges.isEmpty &&
      merge.reusedNodes.isEmpty &&
      merge.skippedEdges.isEmpty;
}

/// Extracts concepts and their relations from the notes a student actually
/// wrote, and merges them into the user's graph.
///
/// Two kinds of evidence are used, both deterministic:
///
/// 1. **Mentions** — a step's Markdown/LaTeX is matched against the graph's
///    canonical names and aliases (through [NameNormalizer], so "Group",
///    "群的定义" and "群" are the same concept). This is what makes
///    block ↔ node navigation possible.
/// 2. **Study order** — the student studied the steps in order on the page.
///    A concept introduced in a later step is treated as depending on the
///    concepts of the step before it. That is a real prerequisite signal in a
///    self-directed session, and it is stated as such in the graph explanation
///    instead of pretending it is a proven mathematical dependency.
///
/// Idempotency is [GraphMerger]'s job: repeated builds reuse nodes by
/// normalized name and skip relations that already exist, so building twice
/// never grows the graph.
class StudyGraphBuilder {
  const StudyGraphBuilder(this.graph);

  final KnowledgeGraph graph;

  /// Concepts a new node may be created for. Everything else stays a mention.
  static const maxNewNodes = 40;

  StudyGraphResult build(NoteDoc doc, {DateTime? now}) {
    final watch = Stopwatch()..start();
    final lexicon = _lexicon();

    final steps = StudyBlocks.stepsFrom(doc.blocks);
    final blocksById = {for (final b in doc.blocks) b.id: b};

    // Declared `Topic:` lines live in the student's own question blocks, which
    // are not part of any step (a step is made of the answer's blocks). Pair
    // each declaration with the first step that starts below it, so the name
    // the student typed is the name the step is filed under.
    final declared = <({int page, double y, String topic})>[];
    for (final block in doc.blocks) {
      if (block.extra['role'] == 'assistant') continue;
      final topic = _declaredTopic(_textOf(block));
      if (topic == null) continue;
      declared.add((page: block.page, y: block.rect.y, topic: topic));
    }
    String? topicFor(List<NoteBlock> stepBlocks) {
      if (stepBlocks.isEmpty) return null;
      var page = stepBlocks.first.page;
      var top = double.infinity;
      for (final block in stepBlocks) {
        if (block.page < page) page = block.page;
        if (block.rect.y < top) top = block.rect.y;
      }
      ({int page, double y, String topic})? best;
      for (final entry in declared) {
        if (entry.page != page || entry.y >= top) continue;
        if (best == null || entry.y > best.y) best = entry;
      }
      return best?.topic;
    }


    // ── 1. per-step concept sets
    final picked = <({StudyStep step, List<String> blockIds, String text, Set<String> known, Set<String> topics})>[];
    for (final step in steps) {
      final buffer = StringBuffer();
      final known = <String>{};
      final topics = <String>{};
      final stepBlocks = [
        for (final id in step.blockIds) ?blocksById[id],
      ];
      final declaredTopic = topicFor(stepBlocks);
      if (declaredTopic != null) topics.add(declaredTopic);
      for (final id in step.blockIds) {
        final block = blocksById[id];
        if (block == null) continue;
        final text = _textOf(block);
        buffer.writeln(text);
        for (final hit in _mentions(text, lexicon)) {
          known.add(hit);
        }
        for (final concept in StudyBlocks.conceptsOf(block)) {
          final resolved = graph.resolve(concept);
          if (resolved != null) known.add(resolved.id);
        }
        // A student can name the concept they are studying with a `Topic: …`
        // line. Without an explicit name new material could never become a
        // node: mentions only ever resolve to concepts the graph already has.
        final declared = _declaredTopic(text);
        if (declared != null) {
          final resolved = graph.resolve(declared);
          if (resolved != null) {
            known.add(resolved.id);
          } else {
            topics.add(declared);
          }
        }
      }
      if (step.topic.trim().isNotEmpty) {
        final resolved = graph.resolve(step.topic.trim());
        if (resolved != null) {
          known.add(resolved.id);
        } else {
          topics.add(step.topic.trim());
        }
      }
      picked.add((
        step: step,
        blockIds: step.blockIds,
        text: buffer.toString().trim(),
        known: known,
        topics: topics,
      ));
    }

    // ── 2. candidate nodes for topics the graph does not know yet
    final candidates = <GraphNode>[];
    final createdIds = <String>{};
    final stamp = now ?? DateTime.now();
    var serial = 0;
    for (final entry in picked) {
      for (final topic in entry.topics) {
        if (candidates.length >= maxNewNodes) break;
        final twin = graph.resolve(topic);
        if (twin != null) {
          entry.known.add(twin.id);
          continue;
        }
        serial++;
        final id = 'ustudy-${_slug(topic)}-$serial';
        candidates.add(
          GraphNode(
            id: id,
            type: NodeType.definition,
            canonicalName: topic,
            summary: _firstSentence(entry.text),
            formalContent: entry.text.length > 1600
                ? '${entry.text.substring(0, 1600)}…'
                : entry.text,
            domainTags: const ['group_theory', 'from_study'],
            remarks: '从笔谈学习笔记中抽取（步骤：${entry.step.kind.labelZh}）。',
            reviewStatus: ReviewStatus.aiGenerated,
            createdAt: stamp,
            updatedAt: stamp,
          ),
        );
        createdIds.add(id);
        entry.known.add(id);
      }
    }

    // ── 3. relations: the step immediately before is the prerequisite set.
    //        Only consecutive steps are linked: if every earlier concept became
    //        a prerequisite, one new node would collect a dozen edges from
    //        concepts studied several turns ago and the graph would turn into
    //        noise instead of a learning path.
    final edges = <CandidateEdge>[];
    var edgeSerial = 0;
    Set<String> previous = const {};
    for (final entry in picked) {
      final current = entry.known;
      final fresh = current.where(createdIds.contains).toSet();
      for (final target in fresh) {
        for (final source in previous) {
          if (source == target) continue;
          final sourceNode = graph.nodeById(source);
          final targetNode = candidates.firstWhere(
            (n) => n.id == target,
            orElse: () => GraphNode(
              id: target,
              type: NodeType.definition,
              canonicalName: target,
              createdAt: stamp,
              updatedAt: stamp,
            ),
          );
          // Task spec §5.3: no proposition → definition dependency. A new
          // study node is a definition, so a proposition must link as related.
          final type = sourceNode?.type == NodeType.proposition
              ? EdgeType.related
              : EdgeType.dependency;
          edgeSerial++;
          edges.add(
            CandidateEdge(
              id: 'uestudy-$edgeSerial',
              sourceRef: source,
              targetRef: targetNode.id,
              type: type,
              explanation: '学习顺序：先学「${sourceNode?.name ?? source}」，'
                  '再学「${targetNode.name}」。',
              confidence: 0.6,
              reviewStatus: ReviewStatus.aiGenerated,
            ),
          );
        }
      }
      previous = current.isEmpty ? previous : current;
    }

    // ── 4. merge (idempotent, transactional)
    final merge = GraphMerger(graph).merge(
      candidateNodes: candidates,
      candidateEdges: edges,
      now: stamp,
    );

    // After a successful merge the fresh nodes exist; map candidate ids to the
    // ids the graph actually ended up with (aliases may have been reused).
    final idMap = <String, String>{};
    for (final candidate in candidates) {
      final resolved = graph.resolve(candidate.canonicalName);
      idMap[candidate.id] = resolved?.id ?? candidate.id;
    }

    final blockConcepts = <String, List<String>>{};
    final links = <StepLink>[];
    for (final entry in picked) {
      final ids = <String>{
        for (final id in entry.known) idMap[id] ?? id,
      }.toList()..sort();
      if (ids.isEmpty) continue;
      for (final blockId in entry.blockIds) {
        blockConcepts[blockId] = ids;
      }
      links.add(
        StepLink(
          step: entry.step,
          blockIds: entry.blockIds,
          conceptIds: ids,
          newConceptIds: [
            for (final id in entry.known)
              if (createdIds.contains(id)) idMap[id] ?? id,
          ]..sort(),
          text: entry.text,
        ),
      );
    }
    watch.stop();
    return StudyGraphResult(
      merge: merge,
      steps: links,
      blockConcepts: blockConcepts,
      extractMicros: watch.elapsedMicroseconds,
    );
  }

  /// normalized name → node id, longest names first so "正规子群" wins over
  /// "子群" when both occur at the same position.
  List<({String key, String id})> _lexicon() {
    final entries = <({String key, String id})>[];
    for (final node in graph.nodes.values) {
      for (final name in <String>{
        node.canonicalName,
        if (node.displayName != null) node.displayName!,
        ...node.aliases,
      }) {
        final key = NameNormalizer.normalize(name);
        if (key.isEmpty) continue;
        // A single CJK character is a real concept name (群, 核, 像); a single
        // latin character would match everything, so keep the 2-char floor
        // for those only.
        if (key.length < 2 && key.runes.first < 0x2E80) continue;
        entries.add((key: key, id: node.id));
      }
    }
    entries.sort((a, b) => b.key.length.compareTo(a.key.length));
    return entries;
  }

  /// Longest-match-wins mention scan.
  ///
  /// Matched characters are blanked out, so "子群" does not also count as a
  /// mention of "群" and "正规子群" does not also count as "子群". Without
  /// this a step that talks about子群 would silently claim every ancestor
  /// concept as well, and the block ↔ node links would be wrong.
  Set<String> _mentions(String text, List<({String key, String id})> lexicon) {
    if (text.trim().isEmpty) return const {};
    final haystack = NameNormalizer.normalize(text).runes.toList();
    final hits = <String>{};
    for (final entry in lexicon) {
      final needle = entry.key.runes.toList();
      if (needle.isEmpty || needle.length > haystack.length) continue;
      var index = 0;
      while (index <= haystack.length - needle.length) {
        var matched = true;
        for (var k = 0; k < needle.length; k++) {
          if (haystack[index + k] != needle[k]) {
            matched = false;
            break;
          }
        }
        if (!matched) {
          index++;
          continue;
        }
        hits.add(entry.id);
        for (var k = 0; k < needle.length; k++) {
          haystack[index + k] = 0; // consume so shorter keys cannot re-match
        }
        index += needle.length;
      }
    }
    return hits;
  }

  /// Mentions only: `blockId -> concept ids`, without touching the graph.
  ///
  /// The editor calls this right after an answer lands, so the concept chips
  /// under the block are available immediately instead of only after a full
  /// graph build.
  Map<String, List<String>> mentionsByBlock(NoteDoc doc) {
    final lexicon = _lexicon();
    final out = <String, List<String>>{};
    for (final block in doc.blocks) {
      if (StudyStep.kindOf(block) == null &&
          block.extra['source'] != 'pen-talk') {
        continue;
      }
      final ids = <String>{
        ..._mentions(_textOf(block), lexicon),
        for (final concept in StudyBlocks.conceptsOf(block))
          if (graph.resolve(concept) case final node?) node.id,
      }.toList()..sort();
      if (ids.isNotEmpty) out[block.id] = ids;
    }
    return out;
  }

  static String _textOf(NoteBlock block) => switch (block) {
    TextBlock(:final markdown) => markdown,
    MathBlock(:final latex) => latex,
    ConceptBlock() => '',
  };

  /// `Topic: index-2 subgroup is normal` on its own line names the concept a
  /// step is about. Returns null when the line is absent or empty.
  ///
  /// The name stops at the first sentence break, so a one-line question like
  /// `Topic: X. Prove that ...` files the node as `X` rather than as the whole
  /// paragraph.
  static String? _declaredTopic(String text) {
    final match = RegExp(
      r'^[ \t]*topic[ \t]*[:：][ \t]*(.+)$',
      caseSensitive: false,
      multiLine: true,
    ).firstMatch(text);
    final raw = match?.group(1)?.trim();
    if (raw == null || raw.isEmpty) return null;
    final cut = raw.split(RegExp(r'[。．.！!？?；;\n]|\s{2,}')).first.trim();
    final name = cut.isEmpty ? raw : cut;
    return name.length > 60 ? name.substring(0, 60) : name;
  }

  static String _firstSentence(String text) {
    final flat = text.replaceAll(RegExp(r'\s+'), ' ').trim();
    if (flat.isEmpty) return '';
    final match = RegExp(r'^(.{1,120}?[。．.!?！？])').firstMatch(flat);
    final sentence = match?.group(1) ?? flat;
    return sentence.length > 120 ? '${sentence.substring(0, 120)}…' : sentence;
  }

  static String _slug(String text) {
    final out = StringBuffer();
    for (final rune in text.runes) {
      if (out.length >= 12) break;
      final char = String.fromCharCode(rune);
      if (RegExp(r'[0-9a-zA-Z]').hasMatch(char)) {
        out.write(char.toLowerCase());
      }
    }
    if (out.isEmpty) {
      // Pure CJK topic: use a stable hash so the id is still deterministic.
      var hash = 0;
      for (final rune in text.runes) {
        hash = (hash * 31 + rune) & 0x7fffffff;
      }
      out.write(hash.toRadixString(36));
    }
    return out.toString();
  }
}
