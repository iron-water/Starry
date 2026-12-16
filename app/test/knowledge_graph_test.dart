import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:starry/core/graph/graph_service.dart';
import 'package:starry/core/model/note.dart';
import 'package:starry/core/model/page.dart';
import 'package:starry/features/knowledge/graph_sgline_service.dart';

void main() {
  late GraphSglineService service;

  setUpAll(() async {
    final graph = await loadSeedGraph(
      load: (path) async {
        // The app ships the same seed as the package; either copy works.
        final file = File('assets/seed/group_theory_v1.json');
        return file.readAsString();
      },
    );
    service = GraphSglineService(graph);
  });

  test('loads the bundled group-theory seed offline', () async {
    expect(service.isAvailable, isTrue);
    expect(service.graph.nodeCount, 23);
    expect(service.graph.edgeCount, 46);
  });

  test('search resolves Chinese names and aliases', () async {
    final results = await service.search('群');
    expect(results, isNotEmpty);
    expect(results.any((c) => c.name == '群'), isTrue);
    expect(results.every((c) => c.id.isNotEmpty), isTrue);
  });

  test('resolve accepts id, canonical name and alias', () async {
    final byId = await service.resolve('gd06');
    expect(byId, isNotNull);
    final byName = await service.resolve('群');
    expect(byName?.id, byId?.id);
    final byAlias = await service.resolve('group');
    expect(byAlias?.id, byId?.id);
  });

  test('neighborhood exposes prerequisites, successors and related', () async {
    final around = await service.neighborhood('gd06');
    expect(around, isNotNull);
    expect(around!.concept.name, '群');
    expect(around.prerequisites, isNotEmpty);
    // Lagrange's theorem is a proposition with its own prerequisites.
    final lagrange = await service.neighborhood('gp03');
    expect(lagrange, isNotNull);
    expect(lagrange!.prerequisites, isNotEmpty);
    expect(lagrange.concept.type, 'proposition');
  });

  test('unknown concept returns null instead of throwing', () async {
    expect(await service.neighborhood('nope'), isNull);
    expect(await service.resolve('no such concept'), isNull);
  });

  group('note concept links', () {
    NoteDoc note() => NoteDoc(
      id: 'n',
      title: 't',
      created: DateTime.utc(2026),
      updated: DateTime.utc(2026),
      pages: [const NotePage(id: 'p1')],
      blocks: const [],
      sgline: const SglineRef(concepts: ['gd06']),
    );

    test('copyWith can clear the sgline field', () {
      final cleared = note().copyWith(clearSgline: true);
      expect(cleared.sgline, isNull);
      final kept = note().copyWith();
      expect(kept.sgline!.concepts, ['gd06']);
    });

    test('concept ids are trimmed, deduplicated and sorted', () {
      expect(normalizeConceptIds([' gp03 ', 'gd06', 'gp03', '', '  ']), [
        'gd06',
        'gp03',
      ]);
      final updated = note().copyWith(
        sgline: SglineRef(
          concepts: normalizeConceptIds(['gp03', 'gd06', 'gp03']),
        ),
      );
      expect(updated.sgline!.concepts, ['gd06', 'gp03']);
    });
  });
}
