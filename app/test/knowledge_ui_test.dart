import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_localizations/flutter_localizations.dart';
import 'package:flutter_riverpod/flutter_riverpod.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:starry_domain/starry_domain.dart';
import 'package:starry/core/vault/vault_index.dart';
import 'package:starry/features/knowledge/concept_sheet.dart';
import 'package:starry/features/knowledge/graph_screen.dart';
import 'package:starry/features/knowledge/graph_sgline_service.dart';
import 'package:starry/features/knowledge/knowledge_providers.dart';
import 'package:starry/features/notes/note_library_controller.dart';
import 'package:starry/l10n/app_localizations.dart';

late KnowledgeGraph graph;

Widget _app(Widget child) => MaterialApp(
  locale: const Locale('zh'),
  localizationsDelegates: const [
    AppLocalizations.delegate,
    GlobalMaterialLocalizations.delegate,
    GlobalWidgetsLocalizations.delegate,
    GlobalCupertinoLocalizations.delegate,
  ],
  supportedLocales: AppLocalizations.supportedLocales,
  theme: ThemeData(useMaterial3: true),
  home: child,
);

void main() {
  setUpAll(() async {
    graph = await loadSeedGraph(
      load: (_) => File('assets/seed/group_theory_v1.json').readAsString(),
    );
  });

  testWidgets('graph screen shows the focused concept and its neighborhood', (
    tester,
  ) async {
    await tester.binding.setSurfaceSize(const Size(1000, 800));
    addTearDown(() => tester.binding.setSurfaceSize(null));

    await tester.pumpWidget(
      ProviderScope(
        overrides: [knowledgeGraphProvider.overrideWith((ref) async => graph)],
        child: _app(const GraphScreen()),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('群'), findsWidgets);
    expect(find.text('前置'), findsOneWidget);
    expect(find.text('后续'), findsOneWidget);
    expect(find.textContaining('还没有笔记'), findsOneWidget);
  });

  testWidgets('concept sheet toggles links and reports the new list', (
    tester,
  ) async {
    await tester.binding.setSurfaceSize(const Size(900, 1200));
    addTearDown(() => tester.binding.setSurfaceSize(null));

    List<String>? latest;
    await tester.pumpWidget(
      ProviderScope(
        overrides: [
          graphSglineServiceProvider.overrideWith(
            (ref) async => GraphSglineService(graph),
          ),
        ],
        child: _app(
          Scaffold(
            body: ConceptSheet(
              linkedIds: const ['gd06'],
              onChanged: (ids) => latest = ids,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // The pre-linked concept is shown as a removable chip.
    expect(find.text('gd06'), findsOneWidget);

    // Search results include 子群; tapping it links another concept.
    final subgroup = find.text('子群');
    expect(subgroup, findsWidgets);
    await tester.tap(subgroup.first);
    await tester.pumpAndSettle();
    expect(latest, isNotNull);
    expect(latest!.length, 2);
    expect(latest, contains('gd06'));

    // Tapping the same chip again unlinks it.
    await tester.tap(subgroup.first);
    await tester.pumpAndSettle();
    expect(latest!.length, 1);
  });

  testWidgets('graph screen lists notes that link to a concept', (
    tester,
  ) async {
    await tester.binding.setSurfaceSize(const Size(1000, 800));
    addTearDown(() => tester.binding.setSurfaceSize(null));

    final summary = NoteSummary(
      id: 'n1',
      relativePath: 'Algebra/Groups',
      title: 'Group notes',
      tags: const [],
      pageCount: 1,
      updated: DateTime.utc(2026),
      excerpt: '',
      sglineConcepts: const ['gd06'],
    );

    await tester.pumpWidget(
      ProviderScope(
        overrides: [
          knowledgeGraphProvider.overrideWith((ref) async => graph),
          libraryProvider.overrideWith(() => _FakeLibrary(summary)),
        ],
        child: _app(const GraphScreen()),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('Group notes'), findsOneWidget);
    expect(find.textContaining('还没有笔记'), findsNothing);
  });
}

class _FakeLibrary extends LibraryController {
  _FakeLibrary(this.summary);

  final NoteSummary summary;

  @override
  Future<LibraryState> build() async => LibraryState(summaries: [summary]);
}
