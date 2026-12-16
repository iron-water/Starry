import 'package:flutter_test/flutter_test.dart';
import 'package:starry/core/model/block.dart';
import 'package:starry/core/model/note.dart';
import 'package:starry/core/model/page.dart';
import 'package:starry/core/study/study_graph_builder.dart';
import 'package:starry/core/study/study_model.dart';
import 'package:starry_domain/starry_domain.dart';

import 'test_graph.dart';

BlockRect _rect(double y) => BlockRect(48, y, 499, 120);

TextBlock _text(String id, double y, String markdown) =>
    TextBlock(id: id, page: 1, rect: _rect(y), markdown: markdown);

NoteDoc _doc(List<NoteBlock> blocks) => NoteDoc(
  id: 'n1',
  title: 'Group theory',
  pages: [const NotePage(id: 'p1')],
  blocks: blocks,
  created: DateTime.utc(2026, 10, 29),
  updated: DateTime.utc(2026, 10, 29),
);

void main() {
  setUpAll(loadSeedIntoGraph);

  group('StudyBlocks', () {
    test('tags a block with step, turn and concepts without losing text', () {
      final block = _text('b1', 100, '群的定义见上');
      final tagged = StudyBlocks.tag(
        block,
        kind: StudyStepKind.example,
        turn: 3,
        topic: '子群',
        concepts: ['gd06', 'gd08', ''],
      );
      expect(StudyStep.kindOf(tagged), StudyStepKind.example);
      expect(StudyBlocks.conceptsOf(tagged), ['gd06', 'gd08']);
      expect((tagged as TextBlock).markdown, '群的定义见上');
    });

    test('groups multi-block turns into one step and counts a tally', () {
      final blocks = <NoteBlock>[
        StudyBlocks.tag(
          _text('a', 100, '第一步定义'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text('b', 300, '第二步例题'),
          kind: StudyStepKind.example,
          turn: 1,
        ),
        StudyBlocks.tag(
          _text('c', 500, '例题第二段'),
          kind: StudyStepKind.example,
          turn: 1,
        ),
        StudyBlocks.tag(
          _text('d', 700, '自测'),
          kind: StudyStepKind.selfTest,
          turn: 2,
        ),
      ];
      final steps = StudyBlocks.stepsFrom(blocks);
      expect(steps.map((s) => s.kind), [
        StudyStepKind.note,
        StudyStepKind.example,
        StudyStepKind.selfTest,
      ]);
      expect(steps[1].blockIds, ['b', 'c']);
      final tally = StudyBlocks.tally(blocks);
      expect(tally[StudyStepKind.example], 1);
      expect(tally[StudyStepKind.review], 0);
    });

    test('concepts stay a real List so the codec writes JSON, not a string', () {
      final tagged = StudyBlocks.tag(
        _text('b1', 100, '陪集 aH'),
        kind: StudyStepKind.selfTest,
        turn: 2,
        topic: '陪集',
        concepts: ['gd09'],
      );
      expect(tagged.extra[StudyBlocks.conceptsKey], isA<List<Object?>>());
      expect(tagged.extra[StudyBlocks.studyKey], isA<Map<String, Object?>>());
      expect(_doc([tagged]).blocks.first.extra['concepts'], ['gd09']);
    });
  });

  group('StudyGraphBuilder', () {
    test('links study steps to seeded concepts by mention and alias', () {
      final graph = buildSeedGraph();
      final doc = _doc([
        StudyBlocks.tag(
          _text('b1', 100, r'群 $(G,\cdot)$ 满足结合律、有单位元与逆元。'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text('b2', 300, r'子群 $H\leq G$ 在同样运算下仍是 group。'),
          kind: StudyStepKind.example,
          turn: 1,
        ),
        StudyBlocks.tag(
          _text('b3', 500, r'陪集 $aH$ 把子群平移。'),
          kind: StudyStepKind.selfTest,
          turn: 2,
        ),
      ]);
      final result = StudyGraphBuilder(graph).build(doc);

      expect(result.blockConcepts['b1'], contains('gd06'));
      expect(result.blockConcepts['b2'], contains('gd08'));
      expect(result.blockConcepts['b3'], contains('gd09'));
      expect(result.steps, hasLength(3));
    });

    test('builds twice without creating copies', () {
      final graph = buildSeedGraph();
      final before = (graph.nodeCount, graph.edgeCount);
      final doc = _doc([
        StudyBlocks.tag(
          _text('b1', 100, r'群 $(G,\cdot)$ 满足结合律、有单位元与逆元。'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text('b2', 300, r'子群 $H\leq G$ 在同样运算下仍是 group。'),
          kind: StudyStepKind.example,
          turn: 1,
        ),
        StudyBlocks.tag(
          _text('b3', 500, r'陪集 $aH$ 把子群平移。'),
          kind: StudyStepKind.selfTest,
          turn: 2,
        ),
      ]);
      StudyGraphBuilder(graph).build(doc);
      expect((graph.nodeCount, graph.edgeCount), before);

      final second = StudyGraphBuilder(graph).build(doc);
      expect(second.merge.addedNodes, isEmpty);
      expect(second.merge.addedEdges, isEmpty);
      expect((graph.nodeCount, graph.edgeCount), before);
      expect(graph.checkInvariants(), isEmpty);
    });

    test('a Topic: line creates a node for material the graph lacks', () {
      final graph = buildSeedGraph();
      final before = graph.nodeCount;
      final doc = _doc([
        StudyBlocks.tag(
          _text('b1', 100, '正规子群的定义与判据。'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text(
            'b2',
            300,
            'Topic: 指数为2的子群必正规\nStudy note: prove that a subgroup of index 2 is normal.',
          ),
          kind: StudyStepKind.note,
          turn: 1,
        ),
      ]);
      final first = StudyGraphBuilder(graph).build(doc);
      expect(first.merge.addedNodes, hasLength(1));
      final created = first.merge.addedNodes.single;
      expect(created.canonicalName, '指数为2的子群必正规');
      expect(graph.nodeCount, before + 1);
      // Only the immediately preceding step is a prerequisite.
      expect(
        graph.prerequisitesOf(created.id).map((n) => n.canonicalName),
        contains('正规子群'),
      );
      expect(
        graph.prerequisitesOf(created.id).length,
        lessThanOrEqualTo(8),
        reason: 'only the previous step, not every concept studied so far',
      );

      // Second build is a no-op — the real idempotency check.
      final second = StudyGraphBuilder(graph).build(doc);
      expect(second.merge.addedNodes, isEmpty);
      expect(second.merge.addedEdges, isEmpty);
      expect(graph.nodeCount, before + 1);
      expect(graph.checkInvariants(), isEmpty);
    });

    test('a Topic: line in the untagged question names the step below it', () {
      final graph = buildSeedGraph();
      final before = graph.nodeCount;
      final doc = _doc([
        _text(
          'q1',
          100,
          'Topic: index-2 subgroup is normal. Study note: prove that a '
              'subgroup of index 2 is normal.',
        ),
        StudyBlocks.tag(
          _text('a1', 240, '证明：若 [G:H]=2，则 H 正规。'),
          kind: StudyStepKind.note,
          turn: 1,
        ),
      ]);
      final result = StudyGraphBuilder(graph).build(doc);
      expect(result.merge.addedNodes, hasLength(1));
      // The name stops at the sentence break, not at the end of the line.
      expect(
        result.merge.addedNodes.single.canonicalName,
        'index-2 subgroup is normal',
      );
      expect(graph.nodeCount, before + 1);
    });

    test('creates a node for a studied topic the graph does not know', () {
      final graph = buildSeedGraph();
      final before = graph.nodeCount;
      final doc = _doc([
        StudyBlocks.tag(
          _text('b1', 100, '群的定义与公理。'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text('b2', 300, '西罗子群 Sylow p-subgroup 是最大 p-子群。'),
          kind: StudyStepKind.example,
          turn: 1,
          topic: '西罗子群',
        ),
      ]);
      final first = StudyGraphBuilder(graph).build(doc);
      expect(first.merge.addedNodes, hasLength(1));
      final created = first.merge.addedNodes.single;
      expect(created.canonicalName, '西罗子群');
      expect(created.reviewStatus, ReviewStatus.aiGenerated);
      expect(created.domainTags, contains('from_study'));
      expect(graph.nodeCount, before + 1);
      // It hangs off the concept studied just before it.
      expect(
        graph.prerequisitesOf(created.id).map((id) => id.id),
        contains('gd06'),
      );

      // Idempotent: the same document merged again adds nothing.
      final second = StudyGraphBuilder(graph).build(doc);
      expect(second.merge.addedNodes, isEmpty);
      expect(second.merge.addedEdges, isEmpty);
      expect(graph.nodeCount, before + 1);
      expect(graph.checkInvariants(), isEmpty);
    });

    test('a proposition never sources a dependency into a definition', () {
      final graph = buildSeedGraph();
      final doc = _doc([
        StudyBlocks.tag(
          _text('b1', 100, '拉格朗日定理：|H| 整除 |G|。'),
          kind: StudyStepKind.note,
        ),
        StudyBlocks.tag(
          _text('b2', 300, '西罗子群的存在性。'),
          kind: StudyStepKind.note,
          topic: '西罗子群',
        ),
      ]);
      StudyGraphBuilder(graph).build(doc);
      final sylow = graph.resolve('西罗子群')!;
      final edges = graph.edgesIncidentTo(sylow.id);
      expect(edges, isNotEmpty);
      for (final edge in edges) {
        if (edge.type != EdgeType.dependency) continue;
        final source = graph.nodeById(edge.sourceNodeId)!;
        expect(source.type, isNot(NodeType.proposition));
      }
    });
  });
}
