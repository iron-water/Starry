import 'dart:math' as math;

import 'package:flutter/material.dart';

import '../../core/graph_view/graph_layout.dart';

/// Imperative handle so the screen can centre on a node without rebuilding
/// the whole layout.
class GraphCanvasController {
  _GraphCanvasState? _state;

  void focusOn(String nodeId) => _state?.focusOn(nodeId, animate: true);

  void fitToView() => _state?.fitToView();

  void zoomBy(double factor) => _state?.zoomBy(factor);

  /// Paint cost of this canvas since [resetPerfCounters].
  Map<String, Object?> perfSummary() =>
      _state?.perfSummary() ?? const <String, Object?>{};

  void resetPerfCounters() => _state?.resetPerfCounters();

  bool get isAttached => _state != null;
}

/// The whole graph on one endless sheet: dependency flows left → right, basic
/// concepts first. Pinch to zoom, drag to pan, tap a node to select it.
///
/// Drawing is batched (one path per edge style, culled to the viewport) and
/// label painters are cached per node, because a per-node `TextPainter` built
/// every frame is what makes a 1000-node graph janky. Visual layout is
/// measured alongside `GraphLayout.compute` ($O(V + E + V \log V)$).
class GraphCanvas extends StatefulWidget {
  const GraphCanvas({
    super.key,
    required this.layout,
    required this.controller,
    this.focusId,
    this.onSelect,
    this.showLabels = true,
  });

  final GraphLayout layout;
  final GraphCanvasController controller;
  final String? focusId;
  final ValueChanged<String>? onSelect;
  final bool showLabels;

  @override
  State<GraphCanvas> createState() => _GraphCanvasState();
}

class _GraphCanvasState extends State<GraphCanvas> {
  double _scale = 0.6;
  Offset _offset = const Offset(40, 40);
  final Map<String, TextPainter> _labelCache = {};

  // Pointer bookkeeping: 1 pointer pans, 2 pinch-zoom around the focal point.
  final Map<int, Offset> _pointers = {};
  double? _pinchStartDistance;
  double _pinchStartScale = 1;
  Offset? _panStart;

  /// Total time this widget spent inside [paint] since it was created. Reported
  /// on every frame so a slow graph is visible in logcat.
  int _paintMicros = 0;
  int _paintFrames = 0;

  @override
  void initState() {
    super.initState();
    widget.controller._state = this;
    _labelCache.clear();
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) fitToView();
    });
  }

  @override
  void didUpdateWidget(covariant GraphCanvas oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!identical(oldWidget.layout, widget.layout)) {
      _labelCache.clear();
    }
    if (oldWidget.focusId != widget.focusId &&
        widget.focusId != null &&
        widget.focusId!.isNotEmpty) {
      focusOn(widget.focusId!, animate: false);
    }
  }

  @override
  void dispose() {
    if (identical(widget.controller._state, this)) {
      widget.controller._state = null;
    }
    for (final painter in _labelCache.values) {
      painter.dispose();
    }
    _labelCache.clear();
    super.dispose();
  }

  Offset _toWorld(Offset screen) => (screen - _offset) / _scale;

  void fitToView() {
    final size = context.size;
    if (size == null || size.isEmpty) return;
    final bounds = widget.layout.bounds;
    if (bounds.width <= 0 || bounds.height <= 0) return;
    const pad = 32.0;
    final scale = math.min(
      (size.width - pad * 2) / bounds.width,
      (size.height - pad * 2) / bounds.height,
    ).clamp(0.05, 2.0);
    setState(() {
      _scale = scale;
      _offset = Offset(
        pad + (size.width - pad * 2 - bounds.width * scale) / 2 -
            bounds.left * scale,
        pad + (size.height - pad * 2 - bounds.height * scale) / 2 -
            bounds.top * scale,
      );
    });
  }

  void focusOn(String nodeId, {bool animate = false}) {
    final placed = widget.layout.byId[nodeId];
    final size = context.size;
    if (placed == null || size == null || size.isEmpty) return;
    const targetScale = 0.85;
    setState(() {
      _scale = targetScale;
      _offset = Offset(
        size.width / 2 - placed.center.dx * targetScale,
        size.height / 2 - placed.center.dy * targetScale,
      );
    });
  }

  void zoomBy(double factor) {
    final size = context.size;
    if (size == null) return;
    final focal = Offset(size.width / 2, size.height / 2);
    setState(() {
      final next = (_scale * factor).clamp(0.05, 3.0);
      final world = _toWorld(focal);
      _scale = next;
      _offset = focal - world * next;
    });
  }

  void _onDown(PointerDownEvent event) {
    _pointers[event.pointer] = event.localPosition;
    if (_pointers.length == 1) {
      _panStart = event.localPosition;
    } else if (_pointers.length == 2) {
      final points = _pointers.values.toList();
      _pinchStartDistance = (points[0] - points[1]).distance;
      _pinchStartScale = _scale;
    }
  }

  void _onMove(PointerMoveEvent event) {
    final previous = _pointers[event.pointer];
    _pointers[event.pointer] = event.localPosition;
    if (_pointers.length >= 2 && _pinchStartDistance != null) {
      final points = _pointers.values.toList();
      final distance = (points[0] - points[1]).distance;
      if (_pinchStartDistance! <= 0) return;
      final focal = (points[0] + points[1]) / 2;
      final world = _toWorld(focal);
      setState(() {
        _scale = (_pinchStartScale * (distance / _pinchStartDistance!))
            .clamp(0.05, 3.0);
        _offset = focal - world * _scale;
      });
      return;
    }
    if (previous != null && _panStart != null) {
      final delta = event.localPosition - previous;
      setState(() => _offset += delta);
    }
  }

  void _onUp(PointerEvent event) {
    final wasSingle = _pointers.length == 1;
    final position = _pointers[event.pointer];
    _pointers.remove(event.pointer);
    if (_pointers.isEmpty) {
      _panStart = null;
      _pinchStartDistance = null;
    }
    if (wasSingle && position != null && event is PointerUpEvent) {
      final hit = widget.layout.hitTest(
        _toWorld(position),
        tolerance: 18 / _scale,
      );
      if (hit != null) widget.onSelect?.call(hit.node.id);
    }
  }

  TextPainter _labelOf(PlacedNode placed, Color color, double fontScale) {
    final key = '${placed.node.id}@$fontScale';
    final cached = _labelCache[key];
    if (cached != null) return cached;
    final painter = TextPainter(
      text: TextSpan(
        text: placed.node.name,
        style: TextStyle(
          fontSize: 11 * fontScale,
          color: color,
          fontWeight: placed.weight >= 4 ? FontWeight.w700 : FontWeight.w500,
        ),
      ),
      textDirection: TextDirection.ltr,
      maxLines: 1,
      ellipsis: '…',
    )..layout(maxWidth: 150);
    _labelCache[key] = painter;
    return painter;
  }

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return LayoutBuilder(
      builder: (context, constraints) {
        return Listener(
          onPointerDown: _onDown,
          onPointerMove: _onMove,
          onPointerUp: _onUp,
          onPointerCancel: _onUp,
          behavior: HitTestBehavior.opaque,
          child: CustomPaint(
            size: Size(constraints.maxWidth, constraints.maxHeight),
            isComplex: true,
            willChange: true,
            painter: _GraphPainter(
              layout: widget.layout,
              scale: _scale,
              offset: _offset,
              focusId: widget.focusId,
              showLabels: widget.showLabels,
              labelOf: _labelOf,
              background: scheme.surface,
              nodeFill: scheme.surfaceContainerHighest,
              nodeStroke: scheme.outlineVariant,
              focusFill: scheme.primary,
              focusText: scheme.onPrimary,
              labelColor: scheme.onSurface,
              dependencyColor: scheme.primary.withValues(alpha: 0.32),
              relatedColor: scheme.tertiary.withValues(alpha: 0.38),
              onPainted: (micros) {
                _paintMicros += micros;
                _paintFrames++;
              },
            ),
          ),
        );
      },
    );
  }

  /// Called by the screen at the end of a measured interaction so the paint
  /// cost of this canvas lands in one logcat line.
  Map<String, Object?> perfSummary() => {
    'paint_frames': _paintFrames,
    'paint_total_ms': (_paintMicros / 1000).toStringAsFixed(2),
    if (_paintFrames > 0)
      'paint_avg_ms': (_paintMicros / _paintFrames / 1000).toStringAsFixed(2),
    'scale': _scale.toStringAsFixed(3),
  };

  void resetPerfCounters() {
    _paintMicros = 0;
    _paintFrames = 0;
  }
}

class _GraphPainter extends CustomPainter {
  _GraphPainter({
    required this.layout,
    required this.scale,
    required this.offset,
    required this.focusId,
    required this.showLabels,
    required this.labelOf,
    required this.background,
    required this.nodeFill,
    required this.nodeStroke,
    required this.focusFill,
    required this.focusText,
    required this.labelColor,
    required this.dependencyColor,
    required this.relatedColor,
    required this.onPainted,
  });

  final GraphLayout layout;
  final double scale;
  final Offset offset;
  final String? focusId;
  final bool showLabels;
  final TextPainter Function(PlacedNode, Color, double) labelOf;
  final Color background;
  final Color nodeFill;
  final Color nodeStroke;
  final Color focusFill;
  final Color focusText;
  final Color labelColor;
  final Color dependencyColor;
  final Color relatedColor;
  final void Function(int micros) onPainted;

  @override
  void paint(Canvas canvas, Size size) {
    final watch = Stopwatch()..start();
    canvas.drawRect(Offset.zero & size, Paint()..color = background);

    final viewport = Rect.fromLTWH(
      (-offset.dx) / scale,
      (-offset.dy) / scale,
      size.width / scale,
      size.height / scale,
    );
    // A little margin so edges entering the viewport are still drawn.
    final visible = layout.visibleIn(viewport.inflate(240 / scale));
    final visibleIds = {for (final node in visible) node.node.id};

    // ── edges: one path per style, so 1000 nodes is 2 draw calls, not 2000.
    final dependencyPath = Path();
    final relatedPath = Path();
    for (final edge in layout.edges) {
      if (!visibleIds.contains(edge.edge.sourceNodeId) &&
          !visibleIds.contains(edge.edge.targetNodeId)) {
        continue;
      }
      final from = edge.from * scale + offset;
      final to = edge.to * scale + offset;
      if (edge.isDependency) {
        dependencyPath
          ..moveTo(from.dx, from.dy)
          ..quadraticBezierTo(
            (from.dx + to.dx) / 2,
            (from.dy + to.dy) / 2,
            to.dx,
            to.dy,
          );
      } else {
        relatedPath
          ..moveTo(from.dx, from.dy)
          ..lineTo(to.dx, to.dy);
      }
    }
    if (!relatedPath.getBounds().isEmpty) {
      canvas.drawPath(
        relatedPath,
        Paint()
          ..style = PaintingStyle.stroke
          ..strokeWidth = 1
          ..color = relatedColor,
      );
    }
    canvas.drawPath(
      dependencyPath,
      Paint()
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.2
        ..color = dependencyColor,
    );

    // ── nodes: filled circle + ring. Culled to the viewport.
    final fill = Paint()..color = nodeFill;
    final ring = Paint()
      ..style = PaintingStyle.stroke
      ..strokeWidth = 1.2
      ..color = nodeStroke;
    final focusPaint = Paint()..color = focusFill;
    for (final node in visible) {
      final center = node.center * scale + offset;
      final radius = math.max(2.5, node.radius * scale);
      final isFocus = node.node.id == focusId;
      canvas.drawCircle(center, radius, isFocus ? focusPaint : fill);
      canvas.drawCircle(center, radius, ring);
      if (isFocus) {
        canvas.drawCircle(
          center,
          radius + 6,
          Paint()
            ..style = PaintingStyle.stroke
            ..strokeWidth = 2
            ..color = focusFill.withValues(alpha: 0.5),
        );
      }
    }

    // ── labels: only where they stay readable, and only for hubs when the
    //    view is zoomed out — this is what keeps a 1000-node paint cheap.
    final labelLimit = visible.where((node) {
      if (!showLabels) return false;
      if (node.node.id == focusId) return true;
      if (scale >= 0.55) return true;
      return node.weight >= 4;
    });
    for (final node in labelLimit) {
      final center = node.center * scale + offset;
      final radius = math.max(2.5, node.radius * scale);
      final isFocus = node.node.id == focusId;
      // Font size follows zoom but stays inside a readable band.
      final fontScale = (scale * 1.35).clamp(0.62, 1.5);
      final painter = labelOf(
        node,
        isFocus ? focusText : labelColor,
        fontScale,
      );
      final textOffset = Offset(
        center.dx + radius + 4,
        center.dy - painter.height / 2,
      );
      if (isFocus) {
        canvas.drawRRect(
          RRect.fromRectAndRadius(
            Rect.fromLTWH(
              textOffset.dx - 3,
              textOffset.dy - 1,
              painter.width + 6,
              painter.height + 2,
            ),
            const Radius.circular(4),
          ),
          Paint()..color = focusFill.withValues(alpha: 0.9),
        );
      }
      painter.paint(canvas, textOffset);
    }
    watch.stop();
    onPainted(watch.elapsedMicroseconds);
  }

  @override
  bool shouldRepaint(_GraphPainter old) =>
      old.layout != layout ||
      old.scale != scale ||
      old.offset != offset ||
      old.focusId != focusId ||
      old.showLabels != showLabels;
}
