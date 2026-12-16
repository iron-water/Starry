import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/scheduler.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../core/graph_view/graph_layout.dart';
import '../../core/perf/graph_bench.dart';
import '../../core/perf/perf_trace.dart';
import '../../l10n/app_localizations.dart';
import 'graph_canvas.dart';

/// One measured condition: a graph size, a run index and what it cost.
class PerfRun {
  PerfRun({
    required this.size,
    required this.run,
    required this.buildMicros,
    required this.layoutMicros,
    required this.nodeCount,
    required this.edgeCount,
    required this.frameBuildMicros,
    required this.frameRasterMicros,
    required this.paintMicros,
    required this.frames,
  });

  final int size;
  final int run;
  final int buildMicros;
  final int layoutMicros;
  final int nodeCount;
  final int edgeCount;

  /// Per-frame build (layout+paint) times collected while panning.
  final List<int> frameBuildMicros;

  /// Per-frame raster times reported by the engine.
  final List<int> frameRasterMicros;

  /// Time this canvas spent inside its own `paint`, summed.
  final int paintMicros;
  final int frames;

  double get buildMs => buildMicros / 1000;
  double get layoutMs => layoutMicros / 1000;
  double get frameBuildMedianMs =>
      PerfTrace.median(frameBuildMicros) / 1000;
  double get frameBuildP90Ms => _pct(frameBuildMicros, 0.90) / 1000;
  double get frameBuildMaxMs =>
      (frameBuildMicros.isEmpty ? 0 : frameBuildMicros.reduce(math.max)) / 1000;
  double get rasterMedianMs => PerfTrace.median(frameRasterMicros) / 1000;
  double get rasterP90Ms => _pct(frameRasterMicros, 0.90) / 1000;
  double get rasterMaxMs =>
      (frameRasterMicros.isEmpty ? 0 : frameRasterMicros.reduce(math.max)) /
      1000;
  double get paintAvgMs =>
      frames == 0 ? 0 : paintMicros / frames / 1000;

  static double _pct(List<int> values, double p) {
    if (values.isEmpty) return 0;
    final sorted = [...values]..sort();
    final index = ((sorted.length - 1) * p).round().clamp(0, sorted.length - 1);
    return sorted[index].toDouble();
  }

  String get logLine =>
      'SG_PERF trace=graph-bench size=$size run=$run nodes=$nodeCount '
      'edges=$edgeCount build_ms=${_f(buildMs)} layout_ms=${_f(layoutMs)} '
      'frame_build_median_ms=${_f(frameBuildMedianMs)} '
      'frame_build_p90_ms=${_f(frameBuildP90Ms)} '
      'frame_build_max_ms=${_f(frameBuildMaxMs)} '
      'raster_median_ms=${_f(rasterMedianMs)} '
      'raster_p90_ms=${_f(rasterP90Ms)} '
      'raster_max_ms=${_f(rasterMaxMs)} paint_avg_ms=${_f(paintAvgMs)} '
      'frames=$frames';

  static String _f(double value) => value.toStringAsFixed(2);
}

/// Measures graph build + layout + rendering on the device itself.
///
/// What each number is:
/// - `build`: [GraphBench.build] — node/edge objects, alias + adjacency +
///   relation indexes. Pure Dart, synchronous.
/// - `layout`: [GraphLayout.compute] — layering, placement, edge geometry,
///   spatial grid.
/// - `frame_build` / `frame_raster`: engine `FrameTiming` values while the
///   canvas is panning, i.e. what the user would feel.
/// - `paint_avg`: time inside this canvas's own `paint` (a subset of
///   frame_build; recorded separately so the cause of a slow frame is visible).
///
/// Not measured here: GPU-side cost of the raster thread beyond what
/// `FrameTiming` reports, and the cost of a *cold* process (Flutter engine
/// start, shader warm-up). Those are covered by `dumpsys gfxinfo` in the
/// report, and are explicitly labelled as such.
class GraphPerfScreen extends ConsumerStatefulWidget {
  const GraphPerfScreen({super.key});

  @override
  ConsumerState<GraphPerfScreen> createState() => _GraphPerfScreenState();
}

class _GraphPerfScreenState extends ConsumerState<GraphPerfScreen>
    with TickerProviderStateMixin {
  final _canvasController = GraphCanvasController();
  final List<PerfRun> _runs = [];
  final List<int> _pendingBuild = [];
  final List<int> _pendingRaster = [];
  GraphLayout? _layout;
  bool _busy = false;
  String _status = '';

  @override
  void dispose() {
    SchedulerBinding.instance.removeTimingsCallback(_onTimings);
    super.dispose();
  }

  void _onTimings(List<FrameTiming> timings) {
    for (final timing in timings) {
      _pendingBuild.add(timing.buildDuration.inMicroseconds);
      _pendingRaster.add(timing.rasterDuration.inMicroseconds);
    }
  }

  Future<void> _runAll() async {
    if (_busy) return;
    setState(() {
      _busy = true;
      _runs.clear();
      _status = 'preparing';
    });
    SchedulerBinding.instance.addTimingsCallback(_onTimings);
    try {
      for (final size in GraphBench.sizes) {
        for (var run = 1; run <= 3; run++) {
          await _runOnce(size, run);
        }
      }
      setState(() => _status = 'done');
    } finally {
      SchedulerBinding.instance.removeTimingsCallback(_onTimings);
      if (mounted) setState(() => _busy = false);
    }
    await _showResults();
  }

  Future<void> _runOnce(int size, int run) async {
    setState(() => _status = 'size $size · run $run');
    _pendingBuild.clear();
    _pendingRaster.clear();

    // Cold-ish build: a brand-new graph object every run.
    final buildWatch = Stopwatch()..start();
    final graph = GraphBench.build(size);
    buildWatch.stop();

    final layoutWatch = Stopwatch()..start();
    final layout = GraphLayout.compute(graph);
    layoutWatch.stop();

    setState(() {
      _layout = layout;
    });
    // Let the canvas mount and draw the first frame before sampling.
    await Future<void>.delayed(const Duration(milliseconds: 120));
    final canvas = _canvasController;
    canvas.resetPerfCounters();
    _pendingBuild.clear();
    _pendingRaster.clear();

    canvas.fitToView();
    await Future<void>.delayed(const Duration(milliseconds: 80));

    // Scripted pan+zoom: 24 steps, ~40 ms apart, so the engine reports real
    // frames instead of one idle frame.
    for (var step = 0; step < 24; step++) {
      canvas.zoomBy(step.isEven ? 1.06 : 0.94);
      await Future<void>.delayed(const Duration(milliseconds: 40));
    }
    await Future<void>.delayed(const Duration(milliseconds: 120));

    final summary = canvas.perfSummary();
    final run_ = PerfRun(
      size: size,
      run: run,
      buildMicros: buildWatch.elapsedMicroseconds,
      layoutMicros: layoutWatch.elapsedMicroseconds,
      nodeCount: graph.nodeCount,
      edgeCount: graph.edgeCount,
      frameBuildMicros: [..._pendingBuild],
      frameRasterMicros: [..._pendingRaster],
      paintMicros: _paintMicrosOf(summary),
      frames: (summary['paint_frames'] as int?) ?? 0,
    );
    debugPrint(run_.logLine);
    setState(() => _runs.add(run_));
  }

  static int _paintMicrosOf(Map<String, Object?> summary) {
    final millis = double.tryParse('${summary['paint_total_ms']}') ?? 0;
    return (millis * 1000).round();
  }

  Future<void> _showResults() async {
    if (!mounted || _runs.isEmpty) return;
    await showDialog<void>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        title: const Text('Graph performance'),
        content: SizedBox(
          width: 620,
          height: 460,
          child: _ResultTable(runs: _runs),
        ),
        actions: [
          TextButton(
            onPressed: () => Navigator.pop(dialogContext),
            child: const Text('Close'),
          ),
        ],
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    final layout = _layout;
    return Scaffold(
      appBar: AppBar(
        title: Text(l10n.perfTitle),
        actions: [
          IconButton(
            tooltip: l10n.perfRun,
            icon: const Icon(Icons.play_arrow),
            onPressed: _busy ? null : _runAll,
          ),
        ],
      ),
      body: Column(
        children: [
          if (_busy || _status.isNotEmpty)
            Container(
              width: double.infinity,
              color: Theme.of(context).colorScheme.surfaceContainerHighest,
              padding: const EdgeInsets.symmetric(horizontal: 16, vertical: 8),
              child: Text(
                _busy ? '${l10n.perfRunning}: $_status' : _status,
                style: const TextStyle(fontSize: 12.5),
              ),
            ),
          Expanded(
            child: layout == null
                ? Center(
                    child: Padding(
                      padding: const EdgeInsets.all(32),
                      child: Text(
                        l10n.perfIntro,
                        textAlign: TextAlign.center,
                      ),
                    ),
                  )
                : GraphCanvas(
                    layout: layout,
                    controller: _canvasController,
                    showLabels: true,
                  ),
          ),
          if (_runs.isNotEmpty)
            SizedBox(
              height: 160,
              child: _ResultTable(runs: _runs, compact: true),
            ),
        ],
      ),
    );
  }
}

class _ResultTable extends StatelessWidget {
  const _ResultTable({required this.runs, this.compact = false});

  final List<PerfRun> runs;
  final bool compact;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final rows = <TableRow>[
      TableRow(
        decoration: BoxDecoration(
          color: scheme.surfaceContainerHighest.withValues(alpha: 0.6),
        ),
        children: [
          for (final header in const [
            'size',
            'run',
            'build ms',
            'layout ms',
            'frame p50',
            'frame p90',
            'frame max',
            'raster p50',
            'paint avg',
            'frames',
          ])
            Padding(
              padding: const EdgeInsets.all(6),
              child: Text(
                header,
                style: const TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w700,
                ),
              ),
            ),
        ],
      ),
      for (final run in runs)
        TableRow(
          children: [
            for (final cell in [
              '${run.size}',
              '${run.run}',
              run.buildMs.toStringAsFixed(2),
              run.layoutMs.toStringAsFixed(2),
              run.frameBuildMedianMs.toStringAsFixed(2),
              run.frameBuildP90Ms.toStringAsFixed(2),
              run.frameBuildMaxMs.toStringAsFixed(2),
              run.rasterMedianMs.toStringAsFixed(2),
              run.paintAvgMs.toStringAsFixed(2),
              '${run.frames}',
            ])
              Padding(
                padding: const EdgeInsets.all(6),
                child: Text(cell, style: const TextStyle(fontSize: 11.5)),
              ),
          ],
        ),
    ];
    return SingleChildScrollView(
      child: Table(
        columnWidths: const {
          0: FlexColumnWidth(1.1),
          1: FlexColumnWidth(0.8),
          2: FlexColumnWidth(1.3),
          3: FlexColumnWidth(1.3),
          4: FlexColumnWidth(1.3),
          5: FlexColumnWidth(1.3),
          6: FlexColumnWidth(1.3),
          7: FlexColumnWidth(1.4),
          8: FlexColumnWidth(1.3),
          9: FlexColumnWidth(1),
        },
        border: TableBorder.all(color: scheme.outlineVariant, width: 0.6),
        defaultVerticalAlignment: TableCellVerticalAlignment.middle,
        children: rows,
      ),
    );
  }
}
