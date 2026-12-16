import '../graph/graph.dart';
import '../graph/validation/graph_validator.dart';

/// Versioned persistence envelope for the graph and user exploration state.
class GraphSnapshot {
  const GraphSnapshot({
    required this.schemaVersion,
    required this.graph,
    required this.state,
  });

  static const currentSchemaVersion = 1;

  final int schemaVersion;
  final KnowledgeGraph graph;
  final AppStateSnapshot state;

  Map<String, dynamic> toJson() => {
        'schemaVersion': schemaVersion,
        'kind': 'sgline.graph_snapshot',
        'graph': graph.toJson(),
        'state': state.toJson(),
      };

  factory GraphSnapshot.fromJson(Map<String, dynamic> json) {
    final schemaVersion = json['schemaVersion'];
    if (schemaVersion is! int ||
        schemaVersion < 1 ||
        schemaVersion > currentSchemaVersion) {
      throw const FormatException('Unsupported graph snapshot schemaVersion');
    }
    if (json['kind'] != 'sgline.graph_snapshot') {
      throw const FormatException('Invalid graph snapshot kind');
    }
    final graphJson = json['graph'];
    final stateJson = json['state'];
    if (graphJson is! Map || stateJson is! Map) {
      throw const FormatException('Graph snapshot is missing graph or state');
    }
    final graph = KnowledgeGraph.fromJson(graphJson.cast<String, dynamic>());
    final report = const GraphValidator().validate(graph);
    if (!report.isValid) {
      throw FormatException('Invalid graph snapshot: ${report.errors.join('; ')}');
    }
    return GraphSnapshot(
      schemaVersion: schemaVersion,
      graph: graph,
      state: AppStateSnapshot.fromJson(stateJson.cast<String, dynamic>()),
    );
  }
}

/// User state that belongs to navigation, not to mathematical graph edges.
class AppStateSnapshot {
  const AppStateSnapshot({
    this.focusedNodeId,
    this.rootNodeId,
    this.focusHistory = const [],
    this.expandedNodeIds = const [],
    this.favoriteNodeIds = const [],
    this.masteredNodeIds = const [],
    this.cameraScale = 1.0,
    this.cameraOffsetX = 0.0,
    this.cameraOffsetY = 0.0,
    this.onboardingCompleted = false,
  });

  final String? focusedNodeId;
  final String? rootNodeId;
  final List<String> focusHistory;
  final List<String> expandedNodeIds;
  final List<String> favoriteNodeIds;
  final List<String> masteredNodeIds;
  final double cameraScale;
  final double cameraOffsetX;
  final double cameraOffsetY;
  final bool onboardingCompleted;

  Map<String, dynamic> toJson() => {
        if (focusedNodeId != null) 'focusedNodeId': focusedNodeId,
        if (rootNodeId != null) 'rootNodeId': rootNodeId,
        'focusHistory': focusHistory,
        'expandedNodeIds': expandedNodeIds,
        'favoriteNodeIds': favoriteNodeIds,
        'masteredNodeIds': masteredNodeIds,
        'cameraScale': cameraScale,
        'cameraOffsetX': cameraOffsetX,
        'cameraOffsetY': cameraOffsetY,
        'onboardingCompleted': onboardingCompleted,
      };

  factory AppStateSnapshot.fromJson(Map<String, dynamic> json) {
    List<String> strings(String key) {
      final value = json[key];
      if (value == null) return const [];
      if (value is! List || value.any((item) => item is! String)) {
        throw FormatException('$key must be a string list');
      }
      return List.unmodifiable(value.cast<String>());
    }

    double number(String key, double fallback) {
      final value = json[key];
      if (value == null) return fallback;
      if (value is! num || !value.isFinite) {
        throw FormatException('$key must be a finite number');
      }
      return value.toDouble();
    }

    final completed = json['onboardingCompleted'];
    if (completed != null && completed is! bool) {
      throw const FormatException('onboardingCompleted must be boolean');
    }
    return AppStateSnapshot(
      focusedNodeId: _optionalString(json, 'focusedNodeId'),
      rootNodeId: _optionalString(json, 'rootNodeId'),
      focusHistory: strings('focusHistory'),
      expandedNodeIds: strings('expandedNodeIds'),
      favoriteNodeIds: strings('favoriteNodeIds'),
      masteredNodeIds: strings('masteredNodeIds'),
      cameraScale: number('cameraScale', 1.0),
      cameraOffsetX: number('cameraOffsetX', 0.0),
      cameraOffsetY: number('cameraOffsetY', 0.0),
      onboardingCompleted: completed as bool? ?? false,
    );
  }

  static String? _optionalString(Map<String, dynamic> json, String key) {
    final value = json[key];
    if (value != null && value is! String) {
      throw FormatException('$key must be a string');
    }
    return value as String?;
  }
}
