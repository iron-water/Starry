import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';

import '../../core/vault/vault_index.dart';
import '../../l10n/app_localizations.dart';
import '../../ui/components/starry_icons.dart';
import 'note_library_controller.dart';

/// Lists notes discovered in the open-note vault so the user can inspect any
/// note, link concepts, or trigger a full-vault graph build.
class NoteVaultSheet extends ConsumerWidget {
  const NoteVaultSheet({
    super.key,
    required this.onOpenNote,
    required this.onBuildAll,
  });

  final Future<void> Function(NoteSummary summary) onOpenNote;
  final Future<void> Function() onBuildAll;

  static Future<void> show(
    BuildContext context, {
    required Future<void> Function(NoteSummary summary) onOpenNote,
    required Future<void> Function() onBuildAll,
  }) {
    return showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder: (_) =>
          NoteVaultSheet(onOpenNote: onOpenNote, onBuildAll: onBuildAll),
    );
  }

  @override
  Widget build(BuildContext context, WidgetRef ref) {
    final l10n = AppLocalizations.of(context);
    final scheme = Theme.of(context).colorScheme;
    final libAsync = ref.watch(libraryProvider);

    return DraggableScrollableSheet(
      expand: false,
      initialChildSize: 0.72,
      minChildSize: 0.4,
      maxChildSize: 0.94,
      builder: (context, controller) => Column(
        children: [
          const SizedBox(height: 10),
          Container(
            width: 36,
            height: 4,
            decoration: BoxDecoration(
              color: scheme.outlineVariant,
              borderRadius: BorderRadius.circular(2),
            ),
          ),
          Padding(
            padding: const EdgeInsets.fromLTRB(20, 12, 12, 8),
            child: Row(
              children: [
                Icon(InkIcons.library, size: 18, color: scheme.primary),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    l10n.notesTitle,
                    style: Theme.of(context).textTheme.titleMedium,
                  ),
                ),
                IconButton(
                  tooltip: l10n.refreshNotes,
                  icon: const Icon(InkIcons.refresh),
                  onPressed: () => ref.read(libraryProvider.notifier).refresh(),
                ),
                TextButton.icon(
                  onPressed: () async {
                    Navigator.pop(context);
                    await onBuildAll();
                  },
                  icon: const Icon(InkIcons.sparkle, size: 16),
                  label: Text(l10n.buildAllNotes),
                ),
              ],
            ),
          ),
          Expanded(
            child: libAsync.when(
              loading: () => const Center(child: CircularProgressIndicator()),
              error: (err, _) => Center(child: Text('$err')),
              data: (state) {
                if (state.summaries.isEmpty) {
                  return Center(
                    child: Padding(
                      padding: const EdgeInsets.all(28),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Text(
                            l10n.noNotesTitle,
                            style: Theme.of(context).textTheme.titleSmall,
                          ),
                          const SizedBox(height: 8),
                          Text(
                            l10n.noNotesBody,
                            textAlign: TextAlign.center,
                            style: TextStyle(color: scheme.onSurfaceVariant),
                          ),
                        ],
                      ),
                    ),
                  );
                }
                return ListView.separated(
                  controller: controller,
                  padding: const EdgeInsets.fromLTRB(16, 4, 16, 24),
                  itemCount: state.summaries.length,
                  separatorBuilder: (_, _) => const SizedBox(height: 6),
                  itemBuilder: (context, index) {
                    final note = state.summaries[index];
                    return ListTile(
                      shape: RoundedRectangleBorder(
                        borderRadius: BorderRadius.circular(12),
                      ),
                      tileColor: scheme.surfaceContainerHighest.withValues(
                        alpha: 0.35,
                      ),
                      title: Text(note.title),
                      subtitle: Text(
                        note.excerpt.isEmpty
                            ? note.relativePath
                            : note.excerpt,
                        maxLines: 2,
                        overflow: TextOverflow.ellipsis,
                      ),
                      trailing: note.sglineConcepts.isEmpty
                          ? const Icon(InkIcons.arrowRight, size: 18)
                          : Chip(
                              label: Text('${note.sglineConcepts.length}'),
                              visualDensity: VisualDensity.compact,
                            ),
                      onTap: () async {
                        Navigator.pop(context);
                        await onOpenNote(note);
                      },
                    );
                  },
                );
              },
            ),
          ),
        ],
      ),
    );
  }
}
