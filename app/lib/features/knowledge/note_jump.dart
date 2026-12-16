import 'package:flutter_riverpod/flutter_riverpod.dart';

/// A pending "open this note and show me this block" request.
///
/// The graph page and the canvas page live in two branches of an indexed
/// stack, so they cannot pass constructor arguments to each other. A one-shot
/// target keeps the navigation honest: the canvas consumes it, pans to the
/// block, highlights it, and clears it.
class NoteJumpTarget {
  const NoteJumpTarget({
    required this.notePath,
    required this.blockId,
    this.conceptId = '',
    this.token = 0,
  });

  final String notePath;
  final String blockId;

  /// The concept the jump came from, shown in the canvas banner.
  final String conceptId;

  /// Distinguishes two jumps to the same block, so the canvas re-reveals.
  final int token;
}

class NoteJumpController extends Notifier<NoteJumpTarget?> {
  @override
  NoteJumpTarget? build() => null;

  void jumpTo({
    required String notePath,
    required String blockId,
    String conceptId = '',
  }) {
    state = NoteJumpTarget(
      notePath: notePath,
      blockId: blockId,
      conceptId: conceptId,
      token: (state?.token ?? 0) + 1,
    );
  }

  void clear() => state = null;
}

final noteJumpProvider = NotifierProvider<NoteJumpController, NoteJumpTarget?>(
  NoteJumpController.new,
);

/// The concept the graph page should focus, set by the canvas when the user
/// taps a concept chip under a pen-talk block.
class GraphFocusRequest {
  const GraphFocusRequest({required this.conceptId, this.token = 0});

  final String conceptId;
  final int token;
}

class GraphFocusController extends Notifier<GraphFocusRequest?> {
  @override
  GraphFocusRequest? build() => null;

  void request(String conceptId) {
    state = GraphFocusRequest(
      conceptId: conceptId,
      token: (state?.token ?? 0) + 1,
    );
  }

  void clear() => state = null;
}

final graphFocusProvider =
    NotifierProvider<GraphFocusController, GraphFocusRequest?>(
      GraphFocusController.new,
    );
