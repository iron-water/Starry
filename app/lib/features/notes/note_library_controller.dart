import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../core/graph/graph_service.dart';
import '../../core/model/note.dart';
import '../../core/vault/note_vault.dart';
import '../../core/vault/vault_index.dart';
import '../settings/settings_controller.dart';

final libraryIndexProvider = FutureProvider<VaultIndex?>((ref) async {
  final vault = await ref.watch(vaultProvider.future);
  if (vault == null) return null;
  final index = VaultIndex(vault);
  await index.loadCache();
  await index.refresh();
  return index;
});

class LibraryState {
  const LibraryState({
    required this.summaries,
    this.loading = false,
    this.error,
  });

  final List<NoteSummary> summaries;
  final bool loading;
  final String? error;

  LibraryState copyWith({
    List<NoteSummary>? summaries,
    bool? loading,
    String? error,
    bool clearError = false,
  }) => LibraryState(
    summaries: summaries ?? this.summaries,
    loading: loading ?? this.loading,
    error: clearError ? null : (error ?? this.error),
  );
}

final libraryProvider =
    AsyncNotifierProvider<LibraryController, LibraryState>(
      LibraryController.new,
    );

class LibraryController extends AsyncNotifier<LibraryState> {
  @override
  Future<LibraryState> build() async {
    final index = await ref.watch(libraryIndexProvider.future);
    return LibraryState(summaries: index?.notes ?? const []);
  }

  VaultIndex? get _index => ref.read(libraryIndexProvider).value;

  Future<void> refresh() async {
    final index = _index;
    if (index == null) return;
    final current = state.value;
    state = AsyncData(
      (current ?? const LibraryState(summaries: [])).copyWith(loading: true),
    );
    try {
      final notes = await index.refresh(force: true);
      final now = state.value ?? const LibraryState(summaries: []);
      state = AsyncData(
        now.copyWith(summaries: notes, loading: false, clearError: true),
      );
    } on Exception catch (e) {
      final now = state.value ?? const LibraryState(summaries: []);
      state = AsyncData(now.copyWith(loading: false, error: '$e'));
    }
  }

  Future<NoteDoc?> readNote(String relativePath) async {
    final vault = await ref.read(vaultProvider.future);
    if (vault == null) return null;
    try {
      return await vault.read(relativePath);
    } on VaultException {
      return null;
    }
  }

  Future<List<NoteDoc>> readAllNotes() async {
    final vault = await ref.read(vaultProvider.future);
    if (vault == null) return const [];
    return vault.readAll();
  }

  Future<NoteDoc?> setNoteConcepts(
    String relativePath,
    List<String> conceptIds,
  ) async {
    final vault = await ref.read(vaultProvider.future);
    if (vault == null) return null;
    final doc = await vault.read(relativePath);
    final ids = normalizeConceptIds(conceptIds);
    final updated = await vault.writeNoteMetadata(
      doc.copyWith(
        sgline: ids.isEmpty ? null : SglineRef(concepts: ids),
        clearSgline: ids.isEmpty,
      ),
    );
    await refresh();
    return updated;
  }
}
