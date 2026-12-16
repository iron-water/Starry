import 'dart:async';

import 'package:flutter/material.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:go_router/go_router.dart';

import '../../core/graph/graph_service.dart';
import '../../l10n/app_localizations.dart';
import '../../ui/components/starry_icons.dart';
import 'knowledge_providers.dart';

/// Links the current note to concepts in the SGline knowledge graph.
///
/// This is a picker, not an editor: it returns the new concept id list and the
/// caller writes it into the note's frontmatter.
class ConceptSheet extends ConsumerStatefulWidget {
  const ConceptSheet({
    super.key,
    required this.linkedIds,
    required this.onChanged,
  });

  final List<String> linkedIds;
  final ValueChanged<List<String>> onChanged;

  static Future<void> show(
    BuildContext context, {
    required List<String> linkedIds,
    required ValueChanged<List<String>> onChanged,
  }) {
    return showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder: (_) => ConceptSheet(linkedIds: linkedIds, onChanged: onChanged),
    );
  }

  @override
  ConsumerState<ConceptSheet> createState() => _ConceptSheetState();
}

class _ConceptSheetState extends ConsumerState<ConceptSheet> {
  late final Set<String> _linked = {...widget.linkedIds};
  final TextEditingController _search = TextEditingController();
  final FocusNode _focus = FocusNode();
  Timer? _debounce;
  String _query = '';

  @override
  void dispose() {
    _debounce?.cancel();
    _search.dispose();
    _focus.dispose();
    super.dispose();
  }

  void _toggle(String id) {
    setState(() {
      if (!_linked.remove(id)) _linked.add(id);
    });
    widget.onChanged(_linked.toList());
  }

  void _onQueryChanged(String value) {
    _debounce?.cancel();
    _debounce = Timer(const Duration(milliseconds: 120), () {
      if (mounted) setState(() => _query = value.trim());
    });
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    final scheme = Theme.of(context).colorScheme;
    final serviceAsync = ref.watch(graphSglineServiceProvider);

    return DraggableScrollableSheet(
      expand: false,
      initialChildSize: 0.72,
      minChildSize: 0.4,
      maxChildSize: 0.95,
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
            padding: const EdgeInsets.fromLTRB(20, 12, 20, 4),
            child: Row(
              children: [
                Icon(InkIcons.graph, size: 18, color: scheme.primary),
                const SizedBox(width: 10),
                Expanded(
                  child: Text(
                    l10n.knowledgeTitle,
                    style: Theme.of(context).textTheme.titleMedium,
                  ),
                ),
                TextButton(
                  onPressed: () => Navigator.pop(context),
                  child: Text(l10n.done),
                ),
              ],
            ),
          ),
          Padding(
            padding: const EdgeInsets.fromLTRB(20, 0, 20, 8),
            child: TextField(
              controller: _search,
              focusNode: _focus,
              decoration: InputDecoration(
                hintText: l10n.searchConcepts,
                prefixIcon: const Icon(InkIcons.search, size: 18),
                suffixIcon: _query.isEmpty
                    ? null
                    : IconButton(
                        icon: const Icon(InkIcons.close, size: 16),
                        onPressed: () {
                          _search.clear();
                          setState(() => _query = '');
                        },
                      ),
              ),
              onChanged: _onQueryChanged,
            ),
          ),
          if (_linked.isNotEmpty)
            Padding(
              padding: const EdgeInsets.fromLTRB(20, 0, 20, 8),
              child: Align(
                alignment: Alignment.centerLeft,
                child: Wrap(
                  spacing: 6,
                  runSpacing: 6,
                  children: [
                    for (final id in _linked)
                      Chip(
                        label: Text(id),
                        onDeleted: () => _toggle(id),
                        visualDensity: VisualDensity.compact,
                      ),
                  ],
                ),
              ),
            ),
          Align(
            alignment: Alignment.centerRight,
            child: Padding(
              padding: const EdgeInsets.only(right: 12),
              child: TextButton.icon(
                onPressed: () {
                  Navigator.pop(context);
                  context.go('/');
                },
                icon: const Icon(InkIcons.graph, size: 16),
                label: Text(l10n.openGraph),
              ),
            ),
          ),
          Expanded(
            child: serviceAsync.when(
              loading: () => const Center(child: CircularProgressIndicator()),
              error: (error, _) => _Message(
                icon: InkIcons.warning,
                text: l10n.knowledgeUnavailable('$error'),
              ),
              data: (service) {
                if (!service.isAvailable) {
                  return _Message(
                    icon: InkIcons.warning,
                    text: l10n.knowledgeUnavailable(''),
                  );
                }
                return FutureBuilder<List<ConceptSummary>>(
                  future: service.search(
                    _query.isEmpty ? '群' : _query,
                    limit: 40,
                  ),
                  builder: (context, snapshot) {
                    final results = snapshot.data ?? const <ConceptSummary>[];
                    if (snapshot.hasError) {
                      return _Message(
                        icon: InkIcons.warning,
                        text: '${snapshot.error}',
                      );
                    }
                    if (results.isEmpty) {
                      return _Message(
                        icon: InkIcons.search,
                        text: l10n.noConceptsFound,
                      );
                    }
                    return ListView.builder(
                      controller: controller,
                      padding: const EdgeInsets.fromLTRB(12, 0, 12, 24),
                      itemCount: results.length,
                      itemBuilder: (context, index) {
                        final concept = results[index];
                        final linked = _linked.contains(concept.id);
                        return ListTile(
                          leading: _TypeDot(type: concept.type),
                          title: Text(concept.name),
                          subtitle: concept.summary.isEmpty
                              ? null
                              : Text(
                                  concept.summary,
                                  maxLines: 2,
                                  overflow: TextOverflow.ellipsis,
                                ),
                          trailing: Icon(
                            linked ? InkIcons.check : InkIcons.add,
                            size: 18,
                            color: linked
                                ? scheme.primary
                                : scheme.onSurfaceVariant,
                          ),
                          onTap: () => _toggle(concept.id),
                        );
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

class _TypeDot extends StatelessWidget {
  const _TypeDot({required this.type});

  final String type;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final isDefinition = type == 'definition';
    return Container(
      width: 28,
      height: 28,
      alignment: Alignment.center,
      decoration: BoxDecoration(
        color: (isDefinition ? scheme.secondary : scheme.primary).withValues(
          alpha: 0.14,
        ),
        borderRadius: BorderRadius.circular(isDefinition ? 7 : 14),
      ),
      child: Text(
        isDefinition ? 'D' : 'P',
        style: TextStyle(
          fontSize: 11,
          fontWeight: FontWeight.w700,
          color: isDefinition ? scheme.secondary : scheme.primary,
        ),
      ),
    );
  }
}

class _Message extends StatelessWidget {
  const _Message({required this.icon, required this.text});

  final IconData icon;
  final String text;

  @override
  Widget build(BuildContext context) => Center(
    child: Padding(
      padding: const EdgeInsets.all(32),
      child: Column(
        mainAxisSize: MainAxisSize.min,
        children: [
          Icon(
            icon,
            size: 28,
            color: Theme.of(context).colorScheme.onSurfaceVariant,
          ),
          const SizedBox(height: 10),
          Text(text, textAlign: TextAlign.center),
        ],
      ),
    ),
  );
}
