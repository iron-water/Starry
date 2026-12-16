import 'package:flutter/material.dart';
import 'package:flutter_math_fork/flutter_math.dart';
import 'package:markdown/markdown.dart' as md;

import '../../core/model/block.dart';
import '../../core/model/note.dart';
import '../../l10n/app_localizations.dart';
import '../../ui/components/starry_icons.dart';

/// Displays an open note's text and LaTeX blocks inside Starry, optionally
/// highlighting a specific [highlightBlockId] jumped from a concept node.
class NotePassageSheet extends StatelessWidget {
  const NotePassageSheet({
    super.key,
    required this.doc,
    this.highlightBlockId,
    this.onEditConcepts,
  });

  final NoteDoc doc;
  final String? highlightBlockId;
  final Future<List<String>?> Function(List<String> initial)? onEditConcepts;

  static Future<void> show(
    BuildContext context, {
    required NoteDoc doc,
    String? highlightBlockId,
    Future<List<String>?> Function(List<String> initial)? onEditConcepts,
  }) {
    return showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      builder: (_) => NotePassageSheet(
        doc: doc,
        highlightBlockId: highlightBlockId,
        onEditConcepts: onEditConcepts,
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final l10n = AppLocalizations.of(context);
    final scheme = Theme.of(context).colorScheme;
    final linked = doc.sgline?.concepts ?? const <String>[];

    return DraggableScrollableSheet(
      expand: false,
      initialChildSize: 0.78,
      minChildSize: 0.45,
      maxChildSize: 0.95,
      builder: (context, scrollController) => Column(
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
                Icon(InkIcons.book, size: 18, color: scheme.primary),
                const SizedBox(width: 10),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        doc.title,
                        style: Theme.of(context).textTheme.titleMedium,
                        maxLines: 1,
                        overflow: TextOverflow.ellipsis,
                      ),
                      if (doc.relativePath != null)
                        Text(
                          doc.relativePath!,
                          style: TextStyle(
                            fontSize: 11.5,
                            color: scheme.onSurfaceVariant,
                          ),
                        ),
                    ],
                  ),
                ),
                if (onEditConcepts != null)
                  TextButton.icon(
                    onPressed: () async {
                      await onEditConcepts!(linked);
                    },
                    icon: const Icon(InkIcons.link, size: 16),
                    label: Text(l10n.linkConcepts),
                  ),
                IconButton(
                  tooltip: l10n.close,
                  icon: const Icon(InkIcons.close),
                  onPressed: () => Navigator.pop(context),
                ),
              ],
            ),
          ),
          Expanded(
            child: doc.blocks.isEmpty && doc.looseMarkdown.trim().isEmpty
                ? Center(
                    child: Text(
                      l10n.noNotesBody,
                      style: TextStyle(color: scheme.onSurfaceVariant),
                    ),
                  )
                : ListView(
                    controller: scrollController,
                    padding: const EdgeInsets.fromLTRB(20, 4, 20, 24),
                    children: [
                      for (final block in doc.blocks)
                        _PassageCard(
                          block: block,
                          highlighted: block.id == highlightBlockId,
                        ),
                      if (doc.looseMarkdown.trim().isNotEmpty)
                        Padding(
                          padding: const EdgeInsets.only(top: 8),
                          child: _MarkdownLatexView(
                            source: doc.looseMarkdown,
                          ),
                        ),
                    ],
                  ),
          ),
        ],
      ),
    );
  }
}

class _PassageCard extends StatelessWidget {
  const _PassageCard({required this.block, required this.highlighted});

  final NoteBlock block;
  final bool highlighted;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Container(
      margin: const EdgeInsets.only(bottom: 10),
      padding: const EdgeInsets.all(12),
      decoration: BoxDecoration(
        color: highlighted
            ? scheme.primaryContainer.withValues(alpha: 0.45)
            : scheme.surfaceContainerHighest.withValues(alpha: 0.35),
        borderRadius: BorderRadius.circular(12),
        border: Border.all(
          color: highlighted ? scheme.primary : scheme.outlineVariant,
          width: highlighted ? 1.8 : 0.8,
        ),
      ),
      child: switch (block) {
        MathBlock(:final latex) => SingleChildScrollView(
          scrollDirection: Axis.horizontal,
          child: Math.tex(
            latex.trim(),
            mathStyle: MathStyle.display,
            textStyle: TextStyle(fontSize: 18, color: scheme.onSurface),
            onErrorFallback: (err) => SelectableText(
              latex,
              style: TextStyle(fontFamily: 'JetBrainsMono', color: scheme.error),
            ),
          ),
        ),
        TextBlock(:final markdown) => _MarkdownLatexView(source: markdown),
        ConceptBlock(:final label, :final conceptId) => Text(
          label.isEmpty ? conceptId : label,
          style: TextStyle(
            fontWeight: FontWeight.w600,
            color: scheme.primary,
          ),
        ),
      },
    );
  }
}

class _MarkdownLatexView extends StatelessWidget {
  const _MarkdownLatexView({required this.source});

  final String source;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    final parts = _splitMath(source);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        for (final part in parts)
          if (part.isMath)
            Padding(
              padding: const EdgeInsets.symmetric(vertical: 6),
              child: SingleChildScrollView(
                scrollDirection: Axis.horizontal,
                child: Math.tex(
                  part.text,
                  mathStyle: MathStyle.display,
                  textStyle: TextStyle(fontSize: 16, color: scheme.onSurface),
                  onErrorFallback: (_) => Text(part.text),
                ),
              ),
            )
          else
            Text(
              _plainMarkdown(part.text),
              style: TextStyle(
                fontSize: 14.5,
                height: 1.5,
                color: scheme.onSurface,
              ),
            ),
      ],
    );
  }

  static List<({bool isMath, String text})> _splitMath(String input) {
    final regex = RegExp(r'\$\$([\s\S]*?)\$\$');
    final out = <({bool isMath, String text})>[];
    var cursor = 0;
    for (final m in regex.allMatches(input)) {
      if (m.start > cursor) {
        final before = input.substring(cursor, m.start).trim();
        if (before.isNotEmpty) out.add((isMath: false, text: before));
      }
      final body = m.group(1)?.trim() ?? '';
      if (body.isNotEmpty) out.add((isMath: true, text: body));
      cursor = m.end;
    }
    if (cursor < input.length) {
      final tail = input.substring(cursor).trim();
      if (tail.isNotEmpty) out.add((isMath: false, text: tail));
    }
    if (out.isEmpty && input.trim().isNotEmpty) {
      out.add((isMath: false, text: input.trim()));
    }
    return out;
  }

  static String _plainMarkdown(String input) {
    final doc = md.Document(extensionSet: md.ExtensionSet.gitHubFlavored);
    final nodes = doc.parse(input);
    final buf = StringBuffer();
    for (final node in nodes) {
      final text = node.textContent.trim();
      if (text.isEmpty) continue;
      if (buf.isNotEmpty) buf.writeln();
      buf.write(text);
    }
    return buf.isEmpty ? input : buf.toString();
  }
}
