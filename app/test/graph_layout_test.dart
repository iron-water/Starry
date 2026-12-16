import 'dart:ui' show Offset, Rect;

import 'package:flutter_test/flutter_test.dart';
import 'package:starry/core/graph_view/graph_layout.dart';
import 'package:starry/core/perf/graph_bench.dart';
import 'package:starry/core/perf/perf_trace.dart';
import 'package:starry_domain/starry_domain.dart';

import 'test_graph.dart';

void main() {
  setUpAll(loadSeedIntoGraph);

  group('GraphBench', () {
    for (final size in GraphBench.sizes) {
      test('builds exactly $size nodes with valid indexes', () {
        final graph = GraphBench.build(size);
        expect(graph.nodeCount, size);
        expect(graph.edgeCount, greaterThan(size));
        expect(graph.checkInvariants(), isEmpty);
        expect(
          GraphValidatorReport.of(graph),
          isEmpty,
          reason: 'benchmark graph must satisfy the same validator as the seed',
        );
      });
    }

    test('is deterministic for the same size', () {
      final a = GraphBench.build(200);
      final b = GraphBench.build(200);
      expect(b.nodeCount, a.nodeCount);
      expect(b.edgeCount, a.edgeCount);
      expect(
        b.edges.keys.toList()..sort(),
        a.edges.keys.toList()..sort(),
      );
    });

    test('rejects sizes that cannot form a graph', () {
      expect(() => GraphBench.build(1), throwsArgumentError);
    });
  });

  group('GraphLayout', () {
    test('places every node and every resolvable edge', () {
      final graph = buildSeedGraph();
      final layout = GraphLayout.compute(graph);
      expect(layout.nodeCount, graph.nodeCount);
      expect(layout.edgeCount, graph.edgeCount);
      expect(layout.byId.keys.length, graph.nodeCount);
      // Group sits to the left of 商群: dependency flow reads left to right.
      final group = layout.byId['gd06']!;
      final quotient = layout.byId['gd11']!;
      expect(group.center.dx, lessThan(quotient.center.dx));
      expect(group.layer, lessThan(quotient.layer));
    });

    test('is deterministic across rebuilds', () {
      final graph = buildSeedGraph();
      final a = GraphLayout.compute(graph);
      final b = GraphLayout.compute(graph);
      for (final id in a.byId.keys) {
        expect(b.byId[id]!.center, a.byId[id]!.center);
        expect(b.byId[id]!.layer, a.byId[id]!.layer);
      }
    });

    test('grid indexes every node exactly once', () {
      final graph = GraphBench.build(500);
      final layout = GraphLayout.compute(graph);
      final seen = <String>{};
      for (final node in layout.visibleIn(layout.bounds)) {
        expect(seen.add(node.node.id), isTrue);
      }
      expect(seen.length, graph.nodeCount);
    });

    test('visibleIn culls nodes outside the viewport', () {
      final graph = GraphBench.build(1000);
      final layout = GraphLayout.compute(graph);
      final slice = layout.visibleIn(
        const Rect.fromLTWH(0, 0, 400, 400),
      );
      expect(slice.length, lessThan(layout.nodeCount));
      for (final node in slice) {
        expect(node.center.dx, lessThan(400 + 220));
        expect(node.center.dy, lessThan(400 + 220));
      }
    });

    test('hitTest finds the node under a point and misses empty space', () {
      final graph = buildSeedGraph();
      final layout = GraphLayout.compute(graph);
      final target = layout.byId['gd09']!;
      expect(layout.hitTest(target.center)?.node.id, 'gd09');
      expect(
        layout.hitTest(const Offset(-5000, -5000)),
        isNull,
      );
    });
  });

  group('PerfTrace', () {
    test('records sync and async phases with a finished line', () async {
      final trace = PerfTrace('t')..start();
      trace.sync('work', () => 1 + 1);
      await trace.phase('wait', () async => Future<void>.delayed(
        const Duration(milliseconds: 5),
      ));
      expect(trace.microsOf('work'), isNotNull);
      final line = trace.finish();
      expect(line, contains('trace=t'));
      expect(line, contains('work='));
      expect(line, contains('wait='));
    });

    test('median handles odd and even counts', () {
      expect(PerfTrace.median([5, 1, 3]), 3);
      expect(PerfTrace.median([4, 1, 3, 2]), 2.5);
      expect(PerfTrace.median([]), 0);
    });
  });
}

/// Thin wrapper so the test states the intent (validator, not just indexes).
abstract final class GraphValidatorReport {
  static List<String> of(KnowledgeGraph graph) => [
    for (final issue in const GraphValidator().validate(graph).issues)
      if (issue.severity == IssueSeverity.error) '${issue.code}: ${issue.message}',
  ];
}
