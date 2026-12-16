import 'dart:convert';
import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:starry/core/graph/user_graph_store.dart';
import 'package:starry_domain/starry_domain.dart';

KnowledgeGraph _seedGraph() {
  final g = KnowledgeGraph();
  final now = DateTime.utc(2026, 1, 1);
  g.upsertNode(
    GraphNode(
      id: 'gd01',
      type: NodeType.definition,
      canonicalName: '二元运算',
      summary: '集合上的二元运算',
      createdAt: now,
      updatedAt: now,
    ),
  );
  g.upsertNode(
    GraphNode(
      id: 'gd06',
      type: NodeType.definition,
      canonicalName: '群',
      summary: '代数结构',
      createdAt: now,
      updatedAt: now,
    ),
  );
  g.upsertEdge(
    GraphEdge(
      id: 'ge01',
      sourceNodeId: 'gd01',
      targetNodeId: 'gd06',
      type: EdgeType.dependency,
      explanation: '群建立在集合上的二元运算之上。',
      createdAt: now,
    ),
  );
  return g;
}

Future<KnowledgeGraph> Function() _seedLoader() =>
    () async => _seedGraph();

void main() {
  late Directory tempDir;

  setUp(() async {
    tempDir = await Directory.systemTemp.createTemp('sgline_graph_test');
  });

  tearDown(() async {
    if (await tempDir.exists()) await tempDir.delete(recursive: true);
  });

  group('UserGraphStore', () {
    test('first load seeds from the seed graph and reports fromSeed', () async {
      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      expect(store.fromSeed, isTrue);
      expect(store.graph.nodeCount, 2);
      expect(store.isDirty, isFalse);
    });

    test('second load reads the persisted user file, not the seed', () async {
      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      final now = DateTime.utc(2026, 1, 2);
      store.putNode(
        GraphNode(
          id: 'udef-1',
          type: NodeType.definition,
          canonicalName: '子群',
          createdAt: now,
          updatedAt: now,
        ),
      );
      await store.saveIfDirty();

      final reloaded = await UserGraphStore.load(
        tempDir.path,
        loadSeed: () async {
          fail('seed must not be re-applied once a user file exists');
        },
      );
      expect(reloaded.fromSeed, isFalse);
      expect(reloaded.graph.nodeCount, 3);
      expect(reloaded.graph.resolve('子群')!.id, 'udef-1');
      // Seed edges survive.
      expect(reloaded.graph.edges.length, 1);
    });

    test('corrupt file is quarantined and seed graph is used', () async {
      final file = File(
        '${tempDir.path}${Platform.pathSeparator}.starry'
        '${Platform.pathSeparator}graph.json',
      );
      await file.parent.create(recursive: true);
      await file.writeAsString('{ not json');

      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      expect(store.fromSeed, isTrue);
      expect(File('${file.path}.corrupt').existsSync(), isTrue);
      expect(file.existsSync(), isFalse);
    });

    test('focus round-trips and survives a restart', () async {
      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      store.setFocusedNode('gd06');
      await store.saveIfDirty();

      final reloaded = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      expect(reloaded.focusedNodeId, 'gd06');
      expect(reloaded.state.focusHistory.first, 'gd06');
    });

    test('focusedNodeId is null when the node was deleted', () async {
      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      store.setFocusedNode('gd06');
      store.removeNode('gd06');
      expect(store.focusedNodeId, isNull);
    });

    test('saveIfDirty is a no-op when nothing changed', () async {
      final store = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      await store.saveIfDirty();
      final file = File(
        '${tempDir.path}${Platform.pathSeparator}.starry'
        '${Platform.pathSeparator}graph.json',
      );
      expect(file.existsSync(), isFalse);
    });
  });

  group('GraphEditService', () {
    late UserGraphStore store;
    late GraphEditService service;

    setUp(() async {
      store = await UserGraphStore.load(tempDir.path, loadSeed: _seedLoader());
      service = GraphEditService(store);
    });

    const stamp = '2026-01-03T00:00:00Z';
    GraphNode node(String name, {NodeType type = NodeType.definition}) =>
        GraphNode(
          id: GraphEditService.newNodeId(type),
          type: type,
          canonicalName: name,
          formalContent: type == NodeType.proposition ? '陈述…' : '',
          assumptions: type == NodeType.proposition ? ['G 是有限群'] : const [],
          conclusions: type == NodeType.proposition ? ['|H| 整除 |G|'] : const [],
          createdAt: DateTime.parse(stamp),
          updatedAt: DateTime.parse(stamp),
        );

    GraphEdge edgeTo(String source, String target, EdgeType type, String id) =>
        GraphEdge(
          id: id,
          sourceNodeId: source,
          targetNodeId: target,
          type: type,
          explanation: '测试关系',
          createdAt: DateTime.parse(stamp),
        );

    test('adds a node and persists it', () async {
      final result = await service.apply(AddNodeEdit(node: node('陪集')));
      expect(result.ok, isTrue, reason: result.error);
      expect(store.graph.resolve('陪集'), isNotNull);
      // apply() flushes the store on success, so the file exists right away.
      expect(store.isDirty, isFalse);
      final file = File(
        '${tempDir.path}${Platform.pathSeparator}.starry'
        '${Platform.pathSeparator}graph.json',
      );
      expect(file.existsSync(), isTrue);
      final reloaded = await UserGraphStore.load(
        tempDir.path,
        loadSeed: _seedLoader(),
      );
      expect(reloaded.graph.resolve('陪集'), isNotNull);
    });

    test('rejects duplicate concept names and points at the twin', () async {
      final result = await service.apply(AddNodeEdit(node: node('群')));
      expect(result.ok, isFalse);
      expect(result.error, 'duplicate-name:gd06');
    });

    test('same name, different type is NOT a duplicate', () async {
      final result = await service.apply(
        AddNodeEdit(node: node('群', type: NodeType.proposition)),
      );
      expect(result.ok, isTrue);
    });

    test('rejects a proposition without assumptions/conclusions', () async {
      final bad = GraphNode(
        id: 'uprop-x',
        type: NodeType.proposition,
        canonicalName: '某某定理',
        createdAt: DateTime.parse(stamp),
        updatedAt: DateTime.parse(stamp),
      );
      final result = await service.apply(AddNodeEdit(node: bad));
      expect(result.ok, isFalse);
      expect(result.error, 'proposition-needs-assumptions-and-conclusions');
    });

    test('rejects a proposition without a formal statement', () async {
      final bad = GraphNode(
        id: 'uprop-x',
        type: NodeType.proposition,
        canonicalName: '某某定理',
        assumptions: const ['G 是群'],
        conclusions: const ['结论'],
        createdAt: DateTime.parse(stamp),
        updatedAt: DateTime.parse(stamp),
      );
      final result = await service.apply(AddNodeEdit(node: bad));
      expect(result.ok, isFalse);
      expect(result.error, 'proposition-needs-formal-statement');
    });

    test('rejects edges with a missing endpoint', () async {
      final result = await service.apply(
        AddEdgeEdit(edge: edgeTo('gd06', 'nope', EdgeType.dependency, 'e1')),
      );
      expect(result.ok, isFalse);
      expect(result.error, 'missing-endpoint');
    });

    test('rejects self loops', () async {
      final result = await service.apply(
        AddEdgeEdit(edge: edgeTo('gd06', 'gd06', EdgeType.related, 'e1')),
      );
      expect(result.ok, isFalse);
      expect(result.error, 'self-loop');
    });

    test(
      'related edges are direction-agnostic: reverse duplicate rejected',
      () async {
        final a = node('交换群');
        await service.apply(AddNodeEdit(node: a));
        final ok = await service.apply(
          AddEdgeEdit(edge: edgeTo('gd06', a.id, EdgeType.related, 'er1')),
        );
        expect(ok.ok, isTrue);
        final dup = await service.apply(
          AddEdgeEdit(edge: edgeTo(a.id, 'gd06', EdgeType.related, 'er2')),
        );
        expect(dup.ok, isFalse);
        expect(dup.error, 'duplicate-relation');
      },
    );

    test('a dependency cannot reverse an existing dependency', () async {
      final result = await service.apply(
        AddEdgeEdit(edge: edgeTo('gd06', 'gd01', EdgeType.dependency, 'ed1')),
      );
      expect(result.ok, isFalse);
      expect(result.error, 'conflicts-with-existing-dependency');
    });

    test('removing a node removes its edges too', () async {
      await service.apply(AddNodeEdit(node: node('交换群')));
      final target = store.graph.resolve('交换群')!;
      await service.apply(
        AddEdgeEdit(
          edge: edgeTo('gd06', target.id, EdgeType.dependency, 'ed2'),
        ),
      );
      expect(store.graph.edgeCount, 2);
      await service.apply(RemoveNodeEdit(nodeId: target.id));
      expect(store.graph.edgeCount, 1);
    });

    test('newNodeId is never derived from the display name', () {
      final a = GraphEditService.newNodeId(NodeType.definition);
      final b = GraphEditService.newNodeId(NodeType.definition);
      expect(a, isNot(equals(b)));
      expect(a.startsWith('udef-'), isTrue);
      expect(b.startsWith('udef-'), isTrue);
      expect(a.contains('群'), isFalse);
    });

    test('snapshot round-trips through JSON unchanged', () async {
      await service.apply(AddNodeEdit(node: node('商群')));
      final json = store.pendingJson;
      final restored = GraphSnapshot.fromJson(
        jsonDecode(json) as Map<String, dynamic>,
      );
      expect(restored.graph.nodeCount, store.graph.nodeCount);
      expect(restored.graph.edgeCount, store.graph.edgeCount);
    });
  });
}
