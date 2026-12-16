import 'dart:math' as math;
import 'dart:ui' show Offset, Rect;

import 'package:starry_domain/starry_domain.dart';

/// A placed node in graph-view coordinates (before the viewport transform).
class PlacedNode {
  const PlacedNode({
    required this.node,
    required this.center,
    required this.radius,
    required this.layer,
    required this.weight,
  });

  final GraphNode node;
  final Offset center;
  final double radius;

  /// Dependency depth: 0 = most basic.
  final int layer;

  /// In + out degree, used for label priority and sizing.
  final int weight;
}

/// A straight edge between two placed nodes.
class PlacedEdge {
  const PlacedEdge({
    required this.edge,
    required this.from,
    required this.to,
  });

  final GraphEdge edge;
  final Offset from;
  final Offset to;

  bool get isDependency => edge.type == EdgeType.dependency;
}

/// The whole laid-out graph: positions, edges and a uniform grid for hit
/// testing and viewport culling.
///
/// Layout is deterministic (no force simulation), so the same graph always
/// draws identically and a measured rebuild can be compared with the previous
/// one. Cost is O(V + E + V log V) — dominated by the within-layer ordering,
/// not by iteration count.
class GraphLayout {
  GraphLayout._({
    required this.nodes,
    required this.edges,
    required this.bounds,
    required this.byId,
    required this.layerCount,
    required this.buildMicros,
  });

  final List<PlacedNode> nodes;
  final List<PlacedEdge> edges;
  final Rect bounds;
  final Map<String, PlacedNode> byId;
  final int layerCount;

  /// Time spent building this layout (measured inside [compute]).
  final int buildMicros;

  static const double _hGap = 210;
  static const double _vGap = 58;
  static const double _margin = 120;
  static const double _cell = 220;

  // Uniform grid over the world rect, for O(1)-ish hit tests.
  int _cols = 1;
  int _rows = 1;
  double _gridLeft = 0;
  double _gridTop = 0;
  List<List<int>> _cells = const [];

  /// Lays the graph out in dependency layers, basic concepts on the left.
  static GraphLayout compute(KnowledgeGraph graph) {
    final watch = Stopwatch()..start();
    final ids = graph.nodes.keys.toList();
    final n = ids.length;
    if (n == 0) {
      watch.stop();
      return GraphLayout._(
        nodes: const [],
        edges: const [],
        bounds: Rect.zero,
        byId: const {},
        layerCount: 0,
        buildMicros: watch.elapsedMicroseconds,
      );
    }

    // ── degree + dependency adjacency (only dependency edges drive layering)
    final outDeg = <String, int>{};
    final inDeg = <String, int>{};
    final successors = <String, List<String>>{};
    for (final edge in graph.edges.values) {
      if (edge.type != EdgeType.dependency) continue;
      successors.putIfAbsent(edge.sourceNodeId, () => []).add(edge.targetNodeId);
      outDeg[edge.sourceNodeId] = (outDeg[edge.sourceNodeId] ?? 0) + 1;
      inDeg[edge.targetNodeId] = (inDeg[edge.targetNodeId] ?? 0) + 1;
    }

    // ── layer = longest dependency path from a root (Kahn), cycles clamped.
    final layer = <String, int>{for (final id in ids) id: 0};
    final remaining = <String, int>{
      for (final id in ids) id: inDeg[id] ?? 0,
    };
    final queue = <String>[
      for (final id in ids)
        if ((inDeg[id] ?? 0) == 0) id,
    ];
    var cursor = 0;
    var visited = 0;
    while (cursor < queue.length) {
      final id = queue[cursor++];
      visited++;
      final base = layer[id] ?? 0;
      for (final next in successors[id] ?? const <String>[]) {
        if ((layer[next] ?? 0) < base + 1) layer[next] = base + 1;
        final left = (remaining[next] ?? 1) - 1;
        remaining[next] = left;
        if (left == 0) queue.add(next);
      }
    }
    if (visited < n) {
      // Nodes inside a dependency cycle never reach in-degree 0; give them the
      // deepest layer so they do not pile up on the roots.
      var maxLayer = 0;
      for (final value in layer.values) {
        if (value > maxLayer) maxLayer = value;
      }
      for (final id in ids) {
        if (remaining[id] != 0) layer[id] = maxLayer + 1;
      }
    }

    // ── bucket by layer, order inside a layer by degree then id (stable).
    var layerCount = 0;
    for (final value in layer.values) {
      if (value + 1 > layerCount) layerCount = value + 1;
    }
    final buckets = List.generate(layerCount, (_) => <String>[]);
    for (final id in ids) {
      buckets[layer[id] ?? 0].add(id);
    }
    final weight = <String, int>{};
    for (final id in ids) {
      weight[id] = (outDeg[id] ?? 0) + (inDeg[id] ?? 0);
    }
    final nodesById = graph.nodes;
    for (final bucket in buckets) {
      bucket.sort((a, b) {
        final byWeight = (weight[b] ?? 0).compareTo(weight[a] ?? 0);
        if (byWeight != 0) return byWeight;
        return a.compareTo(b);
      });
    }

    // ── place: x by layer, y evenly inside the tallest column, centred.
    final tallest = buckets.fold(0, (m, b) => math.max(m, b.length));
    final height = math.max(1, tallest - 1) * _vGap;
    final placed = <PlacedNode>[];
    final byId = <String, PlacedNode>{};
    for (var l = 0; l < layerCount; l++) {
      final bucket = buckets[l];
      final columnHeight = math.max(1, bucket.length - 1) * _vGap;
      final top = _margin + (height - columnHeight) / 2;
      for (var i = 0; i < bucket.length; i++) {
        final id = bucket[i];
        final w = weight[id] ?? 0;
        final node = PlacedNode(
          node: nodesById[id]!,
          center: Offset(_margin + l * _hGap, top + i * _vGap),
          // Bigger hubs draw bigger, so zoomed-out structure stays readable.
          radius: 8 + math.min(14, w * 1.6),
          layer: l,
          weight: w,
        );
        placed.add(node);
        byId[id] = node;
      }
    }

    // ── edges with both endpoints placed.
    final placedEdges = <PlacedEdge>[];
    for (final edge in graph.edges.values) {
      final from = byId[edge.sourceNodeId];
      final to = byId[edge.targetNodeId];
      if (from == null || to == null) continue;
      placedEdges.add(
        PlacedEdge(edge: edge, from: from.center, to: to.center),
      );
    }

    final width = _margin * 2 + math.max(1, layerCount - 1) * _hGap;
    final bounds = Rect.fromLTWH(0, 0, width, height + _margin * 2);
    watch.stop();
    final layout = GraphLayout._(
      nodes: placed,
      edges: placedEdges,
      bounds: bounds,
      byId: byId,
      layerCount: layerCount,
      buildMicros: watch.elapsedMicroseconds,
    ).._buildGrid();
    return layout;
  }

  int get nodeCount => nodes.length;
  int get edgeCount => edges.length;
  int get dependencyEdges => edges.where((e) => e.isDependency).length;

  void _buildGrid() {
    _cols = math.max(1, (bounds.width / _cell).ceil());
    _rows = math.max(1, (bounds.height / _cell).ceil());
    _gridLeft = bounds.left;
    _gridTop = bounds.top;
    _cells = List.generate(_cols * _rows, (_) => <int>[]);
    for (var i = 0; i < nodes.length; i++) {
      final center = nodes[i].center;
      final col = ((center.dx - _gridLeft) / _cell).floor().clamp(0, _cols - 1);
      final row = ((center.dy - _gridTop) / _cell).floor().clamp(0, _rows - 1);
      _cells[row * _cols + col].add(i);
    }
  }

  /// Nodes whose centre falls inside [worldRect]. Used to cull painting, so a
  /// zoomed-in view of a 1000-node graph still draws only what is on screen.
  List<PlacedNode> visibleIn(Rect worldRect) {
    if (_cells.isEmpty) return nodes;
    final c0 = ((worldRect.left - _gridLeft) / _cell).floor().clamp(0, _cols - 1);
    final c1 = ((worldRect.right - _gridLeft) / _cell).floor().clamp(0, _cols - 1);
    final r0 = ((worldRect.top - _gridTop) / _cell).floor().clamp(0, _rows - 1);
    final r1 = ((worldRect.bottom - _gridTop) / _cell).floor().clamp(0, _rows - 1);
    final out = <PlacedNode>[];
    for (var row = r0; row <= r1; row++) {
      for (var col = c0; col <= c1; col++) {
        for (final index in _cells[row * _cols + col]) {
          out.add(nodes[index]);
        }
      }
    }
    return out;
  }

  /// Nearest node within [tolerance] world units of [point].
  PlacedNode? hitTest(Offset point, {double tolerance = 26}) {
    if (_cells.isEmpty) return null;
    final col = ((point.dx - _gridLeft) / _cell).floor();
    final row = ((point.dy - _gridTop) / _cell).floor();
    PlacedNode? best;
    var bestDistance = double.infinity;
    for (var r = row - 1; r <= row + 1; r++) {
      if (r < 0 || r >= _rows) continue;
      for (var c = col - 1; c <= col + 1; c++) {
        if (c < 0 || c >= _cols) continue;
        for (final index in _cells[r * _cols + c]) {
          final candidate = nodes[index];
          final limit = tolerance + candidate.radius;
          final distance = (candidate.center - point).distance;
          if (distance <= limit && distance < bestDistance) {
            best = candidate;
            bestDistance = distance;
          }
        }
      }
    }
    return best;
  }
}
