import 'package:test/test.dart';
import 'package:starry_domain/src/data/graph_snapshot.dart';
import 'package:starry_domain/src/data/knowledge_graph_repository.dart';
import 'package:starry_domain/src/expansion/graph_merge.dart';
import 'package:starry_domain/src/graph/edge.dart';
import 'package:starry_domain/src/graph/graph.dart';
import 'package:starry_domain/src/graph/node.dart';
import 'package:starry_domain/src/graph/normalization/name_normalizer.dart';

GraphNode node(String id, String name, {NodeType type = NodeType.definition}) {
  final date = DateTime.utc(2026);
  return GraphNode(
    id: id,
    type: type,
    canonicalName: name,
    formalContent: type == NodeType.definition ? '定义' : '严格陈述',
    assumptions: type == NodeType.proposition ? const ['条件'] : const [],
    conclusions: type == NodeType.proposition ? const ['结论'] : const [],
    createdAt: date,
    updatedAt: date,
  );
}

void main() {
  test('replacing an edge removes the old adjacency index', () {
    final graph = KnowledgeGraph()
      ..upsertNode(node('a', '甲'))
      ..upsertNode(node('b', '乙'))
      ..upsertNode(node('c', '丙'));
    final time = DateTime.utc(2026);
    graph.upsertEdge(GraphEdge(
      id: 'e',
      sourceNodeId: 'a',
      targetNodeId: 'b',
      type: EdgeType.dependency,
      explanation: '甲是乙的前置',
      createdAt: time,
    ));
    graph.upsertEdge(GraphEdge(
      id: 'e',
      sourceNodeId: 'a',
      targetNodeId: 'c',
      type: EdgeType.dependency,
      explanation: '甲是丙的前置',
      createdAt: time,
    ));
    expect(graph.successorsOf('a').map((item) => item.id), ['c']);
    expect(graph.prerequisitesOf('b'), isEmpty);
    expect(graph.checkInvariants(), isEmpty);
  });

  test('failed merge does not mutate the live graph', () {
    final graph = KnowledgeGraph()..upsertNode(node('a', '甲'));
    final before = graph.toJson();
    final result = GraphMerger(graph).merge(
      candidateNodes: [node('b', '乙')],
      candidateEdges: const [
        CandidateEdge(
          id: 'bad',
          sourceRef: '乙',
          targetRef: 'missing',
          type: EdgeType.dependency,
          explanation: '无法解析',
        ),
      ],
    );
    expect(result.hasErrors, isTrue);
    expect(graph.toJson(), before);
    expect(graph.nodeById('b'), isNull);
  });

  test('snapshot round trip preserves graph and app state', () async {
    final graph = KnowledgeGraph()..upsertNode(node('a', '甲'));
    final snapshot = GraphSnapshot(
      schemaVersion: GraphSnapshot.currentSchemaVersion,
      graph: graph,
      state: const AppStateSnapshot(
        focusedNodeId: 'a',
        rootNodeId: 'a',
        favoriteNodeIds: ['a'],
        masteredNodeIds: ['a'],
      ),
    );
    final repository = InMemoryKnowledgeGraphRepository();
    await repository.save(snapshot);
    final restored = await repository.load();
    expect(restored?.graph.nodeById('a')?.canonicalName, '甲');
    expect(restored?.state.favoriteNodeIds, ['a']);
    expect(restored?.state.masteredNodeIds, ['a']);
  });

  test('english article is normalized before whitespace removal', () {
    expect(NameNormalizer.normalize('the Group'), '群');
  });
}
